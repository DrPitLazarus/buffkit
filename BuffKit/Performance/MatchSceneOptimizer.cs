using HarmonyLib;
using Muse.Environment.SkyLighting;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;

namespace BuffKit.Performance;

/// <summary>
/// Reduces per-frame physics GC allocations, small-prop rendering overhead, distant turret
/// script work, and redundant lighting/post-process overhead during matches:
/// replaces Physics.OverlapSphere allocations in LocalCharacterMotion with OverlapSphereNonAlloc
/// backed by a reusable sized-array pool; configures native spherical Camera.layerCullDistances
/// for Ladder, Helm, and LensFlare layers; throttles distant non-local idle Turret.Update calls;
/// caches CubemapLighting.Update shader-global inputs; and eliminates per-frame Vector2[1] and
/// GetComponent&lt;Camera&gt;() allocations in OffscreenParticles.OnRenderImage.
/// </summary>
[HarmonyPatch]
public static class MatchSceneOptimizer
{
    private const float LayerCullIntervalSeconds = 1.0f;
    private const float LadderCullDist = 180f;
    private const float HelmCullDist = 200f;
    private const float LensFlareCullDist = 350f;
    private const float TurretThrottleSqrDist = 120f * 120f;
    private const float TurretFarSqrDist = 180f * 180f;
    private const float TurretBehindSqrDist = 60f * 60f;
    private const int MaxPooledOverlapSize = 16;
    private const int CubemapRefreshIntervalFrames = 60;

    private static bool _enabled = true;

    internal static bool Enabled => _enabled;

    internal static long OverlapSphereAllocsAvoided { get; private set; }
    internal static long DistantTurretUpdatesSkipped { get; private set; }
    internal static long CameraLayerCullsApplied { get; private set; }
    internal static long CubemapLightingUpdatesSkipped { get; private set; }
    internal static long OffscreenParticleAllocsAvoided { get; private set; }

    private struct CubemapLightingState
    {
        public Texture Sky;
        public Texture Reflections;
        public Cubemap LocalEnvMap;
        public Texture2D LightingGradient;
        public Light KeyLight;
        public HxVolumetricLight Volumetrics;
        public Color SkyTint;
        public Color ReflectionTint;
        public Color CloudTint;
        public Color LightingTint;
        public Color HazeColor;
        public Color LocalEnvColor;
        public Color SkyAmbient;
        public Color HorizonAmbient;
        public Color GroundAmbient;
        public Color KeyLightColor;
        public float AmbientLerp;
        public float AmbientIntensity;
        public float LocalEnvWeight;
        public float HazePoint;
        public float HazeFadeDistance;
        public float HazeToSkyFadeDistance;
        public float VisionLimit;
        public float HazeExponent;
        public float FogDistance;
        public float FogExponent;
        public float KeyLightIntensity;
        public float KeyLightShadowStrength;
        public float LightmapIntensity;
        public float GroundFogHeight;
        public float GroundFogDensity;
        public float GroundFogAccumulation;
        public float GroundFogBrightness;
        public Vector3 KeyLightForward;
        public bool KeyLightEnabled;
        public bool ExperimentalRendering;
        public int LastApplyFrame;

        public bool Matches(in CubemapLightingState other)
        {
            return Sky == other.Sky &&
                   Reflections == other.Reflections &&
                   LocalEnvMap == other.LocalEnvMap &&
                   LightingGradient == other.LightingGradient &&
                   KeyLight == other.KeyLight &&
                   Volumetrics == other.Volumetrics &&
                   SkyTint == other.SkyTint &&
                   ReflectionTint == other.ReflectionTint &&
                   CloudTint == other.CloudTint &&
                   LightingTint == other.LightingTint &&
                   HazeColor == other.HazeColor &&
                   LocalEnvColor == other.LocalEnvColor &&
                   SkyAmbient == other.SkyAmbient &&
                   HorizonAmbient == other.HorizonAmbient &&
                   GroundAmbient == other.GroundAmbient &&
                   KeyLightColor == other.KeyLightColor &&
                   AmbientLerp == other.AmbientLerp &&
                   AmbientIntensity == other.AmbientIntensity &&
                   LocalEnvWeight == other.LocalEnvWeight &&
                   HazePoint == other.HazePoint &&
                   HazeFadeDistance == other.HazeFadeDistance &&
                   HazeToSkyFadeDistance == other.HazeToSkyFadeDistance &&
                   VisionLimit == other.VisionLimit &&
                   HazeExponent == other.HazeExponent &&
                   FogDistance == other.FogDistance &&
                   FogExponent == other.FogExponent &&
                   KeyLightIntensity == other.KeyLightIntensity &&
                   KeyLightShadowStrength == other.KeyLightShadowStrength &&
                   LightmapIntensity == other.LightmapIntensity &&
                   GroundFogHeight == other.GroundFogHeight &&
                   GroundFogDensity == other.GroundFogDensity &&
                   GroundFogAccumulation == other.GroundFogAccumulation &&
                   GroundFogBrightness == other.GroundFogBrightness &&
                   KeyLightForward == other.KeyLightForward &&
                   KeyLightEnabled == other.KeyLightEnabled &&
                   ExperimentalRendering == other.ExperimentalRendering;
        }
    }

    private static readonly MethodInfo _overlapSphereMethod = AccessTools.Method(
        typeof(Physics),
        nameof(Physics.OverlapSphere),
        new[] { typeof(Vector3), typeof(float), typeof(int) });

    private static readonly MethodInfo _overlapSphereCachedMethod = AccessTools.Method(
        typeof(MatchSceneOptimizer),
        nameof(OverlapSphereCached));

    private static readonly MethodInfo _getComponentCameraMethod = FindGetComponentCameraMethod();

    private static readonly MethodInfo _getCachedComponentCameraMethod = AccessTools.Method(
        typeof(MatchSceneOptimizer),
        nameof(GetCachedComponentCamera));

    private static readonly MethodInfo _getBlitOffsetScratchMethod = AccessTools.Method(
        typeof(MatchSceneOptimizer),
        nameof(GetBlitOffsetScratch));

    private static readonly Collider[] _overlapScratch = new Collider[32];
    private static readonly Collider[][] _overlapResultPool = CreateOverlapPool();
    private static readonly Vector2[] _blitOffsetScratch = new Vector2[1];
    private static readonly Dictionary<int, Camera> _componentCameraCache = new();
    private static readonly Dictionary<int, CubemapLightingState> _cubemapStates = new();
    private static readonly float[] _defaultLayerCullDistances = new float[32];
    private static float[] _layerCullDistances;
    private static readonly HashSet<int> _appliedCameraIds = new();
    private static float _nextLayerCullCheckTime;

    private static MethodInfo FindGetComponentCameraMethod()
    {
        foreach (var m in typeof(Component).GetMethods(BindingFlags.Public | BindingFlags.Instance))
        {
            if (m.Name == nameof(Component.GetComponent) && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
            {
                return m.MakeGenericMethod(typeof(Camera));
            }
        }
        return null;
    }

    private static Collider[][] CreateOverlapPool()
    {
        var pool = new Collider[MaxPooledOverlapSize + 1][];
        for (var i = 0; i <= MaxPooledOverlapSize; i++)
        {
            pool[i] = new Collider[i];
        }
        return pool;
    }

    private static void Prepare()
    {
        PerformanceSettings.EnsureRegistered();
    }

    internal static void RegisterSettings()
    {
        Settings.Settings.Instance.AddEntry("performance", "performance/optimize scene culling and physics", OnEnabledChanged, _enabled);
    }

    private static void OnEnabledChanged(bool value)
    {
        _enabled = value;
        if (!_enabled)
        {
            RestoreCameraLayerCulls();
        }
    }

    internal static void ResetCounters()
    {
        OverlapSphereAllocsAvoided = 0;
        DistantTurretUpdatesSkipped = 0;
        CameraLayerCullsApplied = 0;
        CubemapLightingUpdatesSkipped = 0;
        OffscreenParticleAllocsAvoided = 0;
    }

    internal static void ClearCaches()
    {
        RestoreCameraLayerCulls();
        _nextLayerCullCheckTime = 0f;
        _componentCameraCache.Clear();
        _cubemapStates.Clear();
        Array.Clear(_overlapScratch, 0, _overlapScratch.Length);
        for (var i = 1; i <= MaxPooledOverlapSize; i++)
        {
            Array.Clear(_overlapResultPool[i], 0, i);
        }
    }

    private static float[] EnsureLayerCullDistances()
    {
        if (_layerCullDistances != null) return _layerCullDistances;

        var distances = new float[32];
        var ladder = LayerMask.NameToLayer("Ladder");
        if (ladder >= 0 && ladder < 32) distances[ladder] = LadderCullDist;

        var helm = LayerMask.NameToLayer("Helm");
        if (helm >= 0 && helm < 32) distances[helm] = HelmCullDist;

        var lensFlare = LayerMask.NameToLayer("LensFlare");
        if (lensFlare >= 0 && lensFlare < 32) distances[lensFlare] = LensFlareCullDist;

        _layerCullDistances = distances;
        return _layerCullDistances;
    }

    private static void ApplyLayerCullToCamera(Camera cam)
    {
        if (cam == null) return;

        var id = cam.GetInstanceID();
        if (!_appliedCameraIds.Add(id)) return;

        cam.layerCullDistances = EnsureLayerCullDistances();
        cam.layerCullSpherical = true;
        CameraLayerCullsApplied++;
    }

    private static void RestoreCameraLayerCulls()
    {
        if (CameraControl.Exists)
        {
            if (CameraControl.Camera != null)
            {
                CameraControl.Camera.layerCullDistances = _defaultLayerCullDistances;
            }
            if (CameraControl.SecondaryCamera != null)
            {
                CameraControl.SecondaryCamera.layerCullDistances = _defaultLayerCullDistances;
            }
        }

        _appliedCameraIds.Clear();
    }

    public static Collider[] OverlapSphereCached(Vector3 position, float radius, int layerMask)
    {
        if (!_enabled)
        {
            return Physics.OverlapSphere(position, radius, layerMask);
        }

        OverlapSphereAllocsAvoided++;
        var count = Physics.OverlapSphereNonAlloc(position, radius, _overlapScratch, layerMask);
        if (count <= 0)
        {
            return _overlapResultPool[0];
        }

        if (count <= MaxPooledOverlapSize)
        {
            var result = _overlapResultPool[count];
            Array.Copy(_overlapScratch, result, count);
            Array.Clear(_overlapScratch, 0, count);
            return result;
        }

        Array.Clear(_overlapScratch, 0, Math.Min(count, _overlapScratch.Length));
        return Physics.OverlapSphere(position, radius, layerMask);
    }

    [HarmonyPatch(typeof(LocalCharacterMotion), nameof(LocalCharacterMotion.UpdateInteractionTarget))]
    [HarmonyPatch(typeof(LocalCharacterMotion), nameof(LocalCharacterMotion.GetToolTargetId), new[] { typeof(PlayerEquipment) })]
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> ReplaceOverlapSphere_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            if (_overlapSphereMethod != null &&
                _overlapSphereCachedMethod != null &&
                (instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt) &&
                Equals(instruction.operand, _overlapSphereMethod))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = _overlapSphereCachedMethod;
            }

            yield return instruction;
        }
    }

    [HarmonyPatch(typeof(Mission), nameof(Mission.Update))]
    [HarmonyPostfix]
    private static void Mission_Update_Postfix(Mission __instance)
    {
        if (!_enabled || __instance == null || !__instance.MatchInProgress) return;

        var now = Time.unscaledTime;
        if (now < _nextLayerCullCheckTime) return;
        _nextLayerCullCheckTime = now + LayerCullIntervalSeconds;

        if (!CameraControl.Exists) return;
        ApplyLayerCullToCamera(CameraControl.Camera);
        ApplyLayerCullToCamera(CameraControl.SecondaryCamera);
    }

    [HarmonyPatch(typeof(Turret), nameof(Turret.Update))]
    [HarmonyPrefix]
    private static bool Turret_Update_Prefix(Turret __instance)
    {
        if (!_enabled || __instance == null) return true;

        if (__instance.LocalController != null || __instance.TriggerDown || __instance.ActiveShells > 0)
        {
            return true;
        }

        var ship = __instance.Ship;
        if (ship == null || ship.IsLocalShip) return true;

        if (!MatchAirshipOptimizer.TryGetCameraInfo(out var camPos, out var camForward))
        {
            return true;
        }

        var offset = __instance.transform.position - camPos;
        var sqrDist = offset.sqrMagnitude;
        var behindCam = Vector3.Dot(offset, camForward) < 0f;

        if (sqrDist < TurretThrottleSqrDist && (!behindCam || sqrDist <= TurretBehindSqrDist))
        {
            return true;
        }

        if (sqrDist > TurretFarSqrDist || (behindCam && sqrDist > TurretBehindSqrDist))
        {
            if (((Time.frameCount + __instance.GetInstanceID()) % 3) != 0)
            {
                DistantTurretUpdatesSkipped++;
                return false;
            }

            return true;
        }

        if (((Time.frameCount + __instance.GetInstanceID()) & 1) != 0)
        {
            DistantTurretUpdatesSkipped++;
            return false;
        }

        return true;
    }

    [HarmonyPatch(typeof(CubemapLighting), nameof(CubemapLighting.Update))]
    [HarmonyPrefix]
    private static bool CubemapLighting_Update_Prefix(CubemapLighting __instance)
    {
        if (!_enabled || __instance == null) return true;

        var id = __instance.GetInstanceID();
        var frame = Time.frameCount;
        var keyLight = __instance.keyLight;
        var current = new CubemapLightingState
        {
            Sky = __instance.sky,
            Reflections = __instance.reflections,
            LocalEnvMap = __instance.localEnvironmentMap,
            LightingGradient = __instance.lightingGradient,
            KeyLight = keyLight,
            Volumetrics = __instance.volumetrics,
            SkyTint = __instance.skyTint,
            ReflectionTint = __instance.reflectionTint,
            CloudTint = __instance.cloudTint,
            LightingTint = __instance.lightingTint,
            HazeColor = __instance.hazeColor,
            LocalEnvColor = __instance.localEnvironmentColor,
            SkyAmbient = __instance.skyAmbient,
            HorizonAmbient = __instance.horizonAmbient,
            GroundAmbient = __instance.groundAmbient,
            KeyLightColor = __instance.KeyLightColor,
            AmbientLerp = __instance.ambientLerp,
            AmbientIntensity = __instance.ambientIntensity,
            LocalEnvWeight = __instance.localEnvironmentWeight,
            HazePoint = __instance.hazePoint,
            HazeFadeDistance = __instance.hazeFadeDistance,
            HazeToSkyFadeDistance = __instance.hazeToSkyFadeDistance,
            VisionLimit = __instance.visionLimit,
            HazeExponent = __instance.hazeExponent,
            FogDistance = __instance.fogDistance,
            FogExponent = __instance.fogExponent,
            KeyLightIntensity = __instance.KeyLightIntensity,
            KeyLightShadowStrength = keyLight != null ? keyLight.shadowStrength : 0f,
            LightmapIntensity = __instance.lightmapIntensity,
            GroundFogHeight = __instance.groundFogHeight,
            GroundFogDensity = __instance.groundFogDensity,
            GroundFogAccumulation = __instance.groundFogAccumulation,
            GroundFogBrightness = __instance.groundFogBrightness,
            KeyLightForward = __instance.keyLightTransform != null ? __instance.keyLightTransform.forward : Vector3.forward,
            KeyLightEnabled = keyLight != null && keyLight.enabled,
            ExperimentalRendering = GraphicsOptions.ExperimentalRenderingFeatures,
            LastApplyFrame = frame
        };

        if (_cubemapStates.TryGetValue(id, out var prev) &&
            prev.Matches(in current) &&
            (frame - prev.LastApplyFrame) < CubemapRefreshIntervalFrames)
        {
            CubemapLightingUpdatesSkipped++;
            return false;
        }

        _cubemapStates[id] = current;
        return true;
    }

    public static Vector2[] GetBlitOffsetScratch()
    {
        if (!_enabled)
        {
            return new Vector2[1];
        }

        OffscreenParticleAllocsAvoided++;
        return _blitOffsetScratch;
    }

    public static Camera GetCachedComponentCamera(Component comp)
    {
        if (!_enabled || comp == null)
        {
            return comp != null ? comp.GetComponent<Camera>() : null;
        }

        var id = comp.GetInstanceID();
        if (!_componentCameraCache.TryGetValue(id, out var cam))
        {
            cam = comp.GetComponent<Camera>();
            _componentCameraCache[id] = cam;
        }

        OffscreenParticleAllocsAvoided++;
        return cam;
    }

    [HarmonyPatch(typeof(OffscreenParticles), nameof(OffscreenParticles.OnRenderImage), new[] { typeof(RenderTexture), typeof(RenderTexture) })]
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> OffscreenParticles_OnRenderImage_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var list = new List<CodeInstruction>(instructions);
        for (var i = 0; i < list.Count; i++)
        {
            var inst = list[i];
            if (_getBlitOffsetScratchMethod != null &&
                inst.opcode == OpCodes.Ldc_I4_1 &&
                i + 1 < list.Count &&
                list[i + 1].opcode == OpCodes.Newarr &&
                Equals(list[i + 1].operand, typeof(Vector2)))
            {
                inst.opcode = OpCodes.Nop;
                inst.operand = null;
                list[i + 1].opcode = OpCodes.Call;
                list[i + 1].operand = _getBlitOffsetScratchMethod;
                continue;
            }

            if (_getComponentCameraMethod != null &&
                _getCachedComponentCameraMethod != null &&
                (inst.opcode == OpCodes.Call || inst.opcode == OpCodes.Callvirt) &&
                Equals(inst.operand, _getComponentCameraMethod))
            {
                inst.opcode = OpCodes.Call;
                inst.operand = _getCachedComponentCameraMethod;
            }
        }

        return list;
    }

    [HarmonyPatch(typeof(Mission), nameof(Mission.OnDisable))]
    [HarmonyPatch(typeof(ShipRegistry), nameof(ShipRegistry.Clear))]
    [HarmonyPostfix]
    private static void OnMatchEndedOrCleared()
    {
        ClearCaches();
    }
}
