using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace BuffKit.Performance;

/// <summary>
/// Reduces CPU and GC overhead from projectiles, trails, flares, and post-effect Camera.main
/// lookups during matches: caches Camera.main across Bullet, FlareQuad, MultiTrailRenderer, HDR,
/// and OffscreenParticles; culls behind-camera FlareQuads; skips idle and throttles active
/// MultiTrailRenderer mesh rebuilds at high frame rates; and throttles ProFlareBatch occlusion raycasts.
/// </summary>
[HarmonyPatch]
public static class MatchProjectileOptimizer
{
    private const float HighFpsTrailDeltaThreshold = 0.016f;
    private const int FlareRaycastIntervalTicks = 3;

    private static bool _enabled = true;
    private static int _cachedCamFrame = -1;
    private static Camera _cachedMainCamera;
    private static int _proFlareFixedTick;

    private static readonly MethodInfo _cameraMainGetter = AccessTools.PropertyGetter(typeof(Camera), nameof(Camera.main));
    private static readonly MethodInfo _getCachedMainCameraMethod = AccessTools.Method(typeof(MatchProjectileOptimizer), nameof(GetCachedMainCamera));

    internal static bool Enabled => _enabled;

    internal static long CameraMainLookupsCached { get; private set; }
    internal static long IdleTrailUpdatesSkipped { get; private set; }
    internal static long TrailRebuildsThrottled { get; private set; }
    internal static long FlareQuadsCulled { get; private set; }
    internal static long FlareRaycastsThrottled { get; private set; }

    private static void Prepare()
    {
        PerformanceSettings.EnsureRegistered();
    }

    internal static void RegisterSettings()
    {
        Settings.Settings.Instance.AddEntry("performance", "performance/optimize projectiles and flares", v => _enabled = v, _enabled);
    }

    internal static void ResetCounters()
    {
        CameraMainLookupsCached = 0;
        IdleTrailUpdatesSkipped = 0;
        TrailRebuildsThrottled = 0;
        FlareQuadsCulled = 0;
        FlareRaycastsThrottled = 0;
    }

    internal static void ClearCaches()
    {
        _cachedCamFrame = -1;
        _cachedMainCamera = null;
        _proFlareFixedTick = 0;
    }

    public static Camera GetCachedMainCamera()
    {
        if (!_enabled)
        {
            return Camera.main;
        }

        CameraMainLookupsCached++;
        var frame = Time.frameCount;
        if (_cachedCamFrame == frame && _cachedMainCamera != null)
        {
            return _cachedMainCamera;
        }

        _cachedCamFrame = frame;
        _cachedMainCamera = (CameraControl.Exists && CameraControl.Camera != null)
            ? CameraControl.Camera
            : Camera.main;
        return _cachedMainCamera;
    }

    [HarmonyPatch(typeof(BulletManager.Bullet), nameof(BulletManager.Bullet.Update), new[] { typeof(float), typeof(int) })]
    [HarmonyPatch(typeof(FlareQuad), nameof(FlareQuad.LateUpdate))]
    [HarmonyPatch(typeof(MultiTrailRenderer), nameof(MultiTrailRenderer.LateUpdate))]
    [HarmonyPatch(typeof(HDR), nameof(HDR.OnRenderImage), new[] { typeof(RenderTexture), typeof(RenderTexture) })]
    [HarmonyPatch(typeof(OffscreenParticles), nameof(OffscreenParticles.OnRenderImage), new[] { typeof(RenderTexture), typeof(RenderTexture) })]
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> ReplaceCameraMain_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            if (_cameraMainGetter != null &&
                _getCachedMainCameraMethod != null &&
                (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) &&
                Equals(instruction.operand, _cameraMainGetter))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = _getCachedMainCameraMethod;
            }

            yield return instruction;
        }
    }

    [HarmonyPatch(typeof(FlareQuad), nameof(FlareQuad.LateUpdate))]
    [HarmonyPrefix]
    private static bool FlareQuad_LateUpdate_Prefix(FlareQuad __instance)
    {
        if (!_enabled || __instance == null || __instance.transform == null) return true;

        if (MatchAirshipOptimizer.TryGetCameraInfo(out var camPos, out var camForward) &&
            Vector3.Dot(__instance.transform.position - camPos, camForward) < 0f)
        {
            FlareQuadsCulled++;
            return false;
        }

        return true;
    }

    [HarmonyPatch(typeof(MultiTrailRenderer), nameof(MultiTrailRenderer.LateUpdate))]
    [HarmonyPrefix]
    private static bool MultiTrailRenderer_LateUpdate_Prefix(MultiTrailRenderer __instance)
    {
        if (!_enabled || __instance == null) return true;

        var hasActiveTrail = false;
        var trails = __instance.trails;
        if (trails != null)
        {
            for (var i = 0; i < trails.Count; i++)
            {
                var trail = trails[i];
                if (trail != null && trail.samples != null && trail.samples.Count >= 2)
                {
                    hasActiveTrail = true;
                    break;
                }
            }
        }

        if (!hasActiveTrail)
        {
            if (__instance.mf == null || __instance.mf.sharedMesh == null || __instance.mf.sharedMesh.vertexCount == 0)
            {
                IdleTrailUpdatesSkipped++;
                return false;
            }

            return true;
        }

        if (Time.unscaledDeltaTime < HighFpsTrailDeltaThreshold &&
            ((Time.frameCount + __instance.GetInstanceID()) & 1) != 0)
        {
            TrailRebuildsThrottled++;
            return false;
        }

        return true;
    }

    [HarmonyPatch(typeof(ProFlareBatch), nameof(ProFlareBatch.FixedUpdate))]
    [HarmonyPrefix]
    private static bool ProFlareBatch_FixedUpdate_Prefix(ProFlareBatch __instance)
    {
        if (!_enabled || __instance == null || __instance.dirty) return true;

        if (__instance.FlaresList == null || __instance.FlaresList.Count == 0)
        {
            FlareRaycastsThrottled++;
            return false;
        }

        _proFlareFixedTick++;
        if ((_proFlareFixedTick % FlareRaycastIntervalTicks) != 0)
        {
            FlareRaycastsThrottled++;
            return false;
        }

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
