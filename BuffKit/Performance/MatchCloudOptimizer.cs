using HarmonyLib;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace BuffKit.Performance;

/// <summary>
/// Reduces GPU fillrate/overdraw and CPU overhead from gas/weather clouds during matches:
/// lowers volumetric cloud billboard density, caps ParticleCloudRenderer.maxParticleSize
/// (fixing Submit resetting it to 10f), stops ParticleCloudRenderer.Update from mutating
/// material color every frame after fade completion, relaxes QuadParticleRenderer billboard
/// rebuild frequency, and restores WeatherCell.Update throttling.
/// </summary>
[HarmonyPatch]
public static class MatchCloudOptimizer
{
    private const float DistantQuadCloudSqrDist = 150f * 150f;
    private const float NearAngleRebuildThreshold = 0.008f;
    private const float FarAngleRebuildThreshold = 0.02f;

    private static bool _enabled = true;
    private static bool _firstPrepare = true;

    internal static bool Enabled => _enabled;

    internal static long CloudsInitializedOptimized { get; private set; }
    internal static long CloudFadeUpdatesSkipped { get; private set; }
    internal static long QuadCloudRebuildsSkipped { get; private set; }
    internal static long WeatherCellUpdatesThrottled { get; private set; }

    private static void Prepare()
    {
        if (!_firstPrepare) return;
        _firstPrepare = false;

        Settings.Settings.Instance.AddEntry("performance", "performance/optimize cloud effects", v => _enabled = v, _enabled);
    }

    internal static void ResetCounters()
    {
        CloudsInitializedOptimized = 0;
        CloudFadeUpdatesSkipped = 0;
        QuadCloudRebuildsSkipped = 0;
        WeatherCellUpdatesThrottled = 0;
    }

    [HarmonyPatch(typeof(CloudSystem), nameof(CloudSystem.Initialize))]
    [HarmonyPrefix]
    private static void CloudSystem_Initialize_Prefix(CloudSystem __instance)
    {
        if (!_enabled || __instance == null) return;

        // CloudEffect.Initialize falls through to Normal when PixelLightCountSetting == Off.
        if (GraphicsOptions.PixelLightCountSetting <= GraphicsOptions.LightQuality.Low)
        {
            __instance.Density = CloudSystem.ParticleDensity.Minimal;
        }
        else if (__instance.Density == CloudSystem.ParticleDensity.High || __instance.Density == CloudSystem.ParticleDensity.Normal)
        {
            __instance.Density = CloudSystem.ParticleDensity.Low;
        }

        CloudsInitializedOptimized++;
    }

    [HarmonyPatch(typeof(ParticleCloudRenderer), nameof(ParticleCloudRenderer.Submit), new[] { typeof(List<CloudParticle>) })]
    [HarmonyPostfix]
    private static void ParticleCloudRenderer_Submit_Postfix(ParticleCloudRenderer __instance)
    {
        if (!_enabled || __instance == null || __instance.renderer == null) return;

        // Submit() unconditionally resets maxParticleSize to 10f, causing massive billboard overdraw near clouds.
        __instance.renderer.maxParticleSize = 1.0f;
        if (!GraphicsOptions.ExperimentalRenderingFeatures && __instance.renderer.shadowCastingMode != ShadowCastingMode.Off)
        {
            __instance.renderer.shadowCastingMode = ShadowCastingMode.Off;
        }
    }

    [HarmonyPatch(typeof(ParticleCloudRenderer), nameof(ParticleCloudRenderer.Update))]
    [HarmonyPrefix]
    private static bool ParticleCloudRenderer_Update_Prefix(ParticleCloudRenderer __instance)
    {
        if (!_enabled || __instance == null) return true;

        if (__instance.fadeTime <= 0f)
        {
            CloudFadeUpdatesSkipped++;
            return false;
        }

        __instance.fadeTimer += Time.deltaTime;
        if (__instance.fadeTimer >= __instance.fadeTime)
        {
            __instance.Alpha = __instance.endAlpha;
            __instance.fadeTime = 0f;
            return false;
        }

        __instance.Alpha = Mathf.Lerp(__instance.startAlpha, __instance.endAlpha, __instance.fadeTimer / __instance.fadeTime);
        return false;
    }

    [HarmonyPatch(typeof(QuadParticleRenderer), nameof(QuadParticleRenderer.OnWillRenderObject))]
    [HarmonyPrefix]
    private static bool QuadParticleRenderer_OnWillRenderObject_Prefix(QuadParticleRenderer __instance)
    {
        if (!_enabled || __instance == null) return true;
        if (__instance.cloudMesh == null || !__instance.faceCamera) return false;

        var cam = Camera.current;
        if (cam == null) return false;

        var camTransform = cam.transform;
        var angleDelta = 1f - Vector3.Dot(__instance.face, camTransform.forward);
        var sysPos = __instance.systemTransform != null ? __instance.systemTransform.position : __instance.transform.position;
        var sqrDist = (camTransform.position - sysPos).sqrMagnitude;

        var isDistant = sqrDist > DistantQuadCloudSqrDist;
        if (isDistant && ((Time.frameCount + __instance.GetInstanceID()) & 3) != 0)
        {
            QuadCloudRebuildsSkipped++;
            return false;
        }

        var angleThreshold = isDistant ? FarAngleRebuildThreshold : NearAngleRebuildThreshold;
        var distThreshold = __instance.distanceFactor * sqrDist * 2f;
        if (angleDelta <= angleThreshold && Mathf.Abs(sqrDist - __instance.lastDistance) <= distThreshold)
        {
            QuadCloudRebuildsSkipped++;
            return false;
        }

        return true;
    }

    [HarmonyPatch(typeof(WeatherCell), nameof(WeatherCell.Update))]
    [HarmonyPrefix]
    private static bool WeatherCell_Update_Prefix(WeatherCell __instance)
    {
        if (!_enabled || __instance == null) return true;

        if (((Time.frameCount + __instance.GetInstanceID()) & 3) != 0)
        {
            WeatherCellUpdatesThrottled++;
            return false;
        }

        return true;
    }
}
