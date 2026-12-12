using HarmonyLib;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace BuffKit.Performance;

/// <summary>
/// Reduces per-frame CPU and GC overhead that scales with the number of active airships in a match:
/// eliminates per-frame array/delegate/LINQ allocations (including ShipAssetBehaviour armor status transitions
/// and UIRepairComponentView filtering), caches Animation and Collider lookups,
/// and throttles distant non-local airship visuals (flags, balloon blends, light culling, gun glow).
/// </summary>
[HarmonyPatch]
public static class MatchAirshipOptimizer
{
    private const float DistantShipSqrDist = 180f * 180f;
    private const float GunGlowThrottleSqrDist = 200f * 200f;
    private const float FarLightCullSqrDist = 260f * 260f;
    private const float FlagThrottleSqrDist = 120f * 120f;
    private const float FlagSkipSqrDist = 300f * 300f;

    private static bool _enabled = true;
    private static bool _firstPrepare = true;

    internal static bool Enabled => _enabled;

    internal static long OverlayAllocsAvoided { get; private set; }
    internal static long GunLateUpdatesCached { get; private set; }
    internal static long GunGlowUpdatesThrottled { get; private set; }
    internal static long LightCullsSkipped { get; private set; }
    internal static long BalloonBlendsThrottled { get; private set; }
    internal static long FlagUpdatesThrottled { get; private set; }
    internal static long ArmorStatusAllocsAvoided { get; private set; }
    internal static long RepairViewAllocsAvoided { get; private set; }

    private struct ArmorStatusState
    {
        public CompositeEffectSet StatusEffects;
        public int Bucket; // 0 = Destroyed (ArmorHealth == 0f), 1 = Damaged (< 0.5f), 2 = Healthy (>= 0.5f)
    }

    private static int _cachedCamFrame = -1;
    private static bool _cachedHasCam;
    private static Vector3 _cachedCamPos;
    private static Vector3 _cachedCamForward;

    private static readonly Dictionary<int, Animation> _gunAnimCache = new();
    private static readonly Dictionary<int, Comparison<LightEffect>> _lightComparerCache = new();
    private static readonly Dictionary<int, float> _nextLightCullTime = new();
    private static readonly Dictionary<int, ArmorStatusState> _armorStatusCache = new();
    private static readonly List<Repairable> _repairIndicatorScratch = new(16);
    private static Collider _lastRepairCollider;
    private static Repairable _cachedRepairable;
    private static Collider _lastHelmCollider;
    private static UsablePart _cachedHelm;

    private static void Prepare()
    {
        if (!_firstPrepare) return;
        _firstPrepare = false;

        Settings.Settings.Instance.AddEntry("performance", "performance/optimize airships", v => _enabled = v, _enabled);
    }

    internal static void ResetCounters()
    {
        OverlayAllocsAvoided = 0;
        GunLateUpdatesCached = 0;
        GunGlowUpdatesThrottled = 0;
        LightCullsSkipped = 0;
        BalloonBlendsThrottled = 0;
        FlagUpdatesThrottled = 0;
        ArmorStatusAllocsAvoided = 0;
        RepairViewAllocsAvoided = 0;
    }

    internal static void ClearCaches()
    {
        _gunAnimCache.Clear();
        _lightComparerCache.Clear();
        _nextLightCullTime.Clear();
        _armorStatusCache.Clear();
        _repairIndicatorScratch.Clear();
        _lastRepairCollider = null;
        _cachedRepairable = null;
        _lastHelmCollider = null;
        _cachedHelm = null;
    }

    /// <summary>
    /// Returns the active camera's world position and forward vector, cached once per frame.
    /// </summary>
    internal static bool TryGetCameraInfo(out Vector3 position, out Vector3 forward)
    {
        var frame = Time.frameCount;
        if (_cachedCamFrame == frame)
        {
            position = _cachedCamPos;
            forward = _cachedCamForward;
            return _cachedHasCam;
        }

        _cachedCamFrame = frame;
        Transform camTransform = null;
        if (CameraControl.Exists)
        {
            if (CameraControl.Camera != null)
            {
                camTransform = CameraControl.Camera.transform;
            }
            else if (CameraControl.Transform != null)
            {
                camTransform = CameraControl.Transform;
            }
        }

        if (camTransform == null)
        {
            var mainCam = Camera.main;
            if (mainCam != null)
            {
                camTransform = mainCam.transform;
            }
        }

        if (camTransform != null)
        {
            _cachedHasCam = true;
            _cachedCamPos = camTransform.position;
            _cachedCamForward = camTransform.forward;
        }
        else if (CameraControl.Exists)
        {
            _cachedHasCam = true;
            _cachedCamPos = CameraControl.TargetPosition;
            _cachedCamForward = Vector3.forward;
        }
        else
        {
            _cachedHasCam = false;
            _cachedCamPos = Vector3.zero;
            _cachedCamForward = Vector3.forward;
        }

        position = _cachedCamPos;
        forward = _cachedCamForward;
        return _cachedHasCam;
    }

    [HarmonyPatch(typeof(MeshCacheController), nameof(MeshCacheController.DrawOverlayEffect), new[] { typeof(Material), typeof(MaterialPropertyBlock) })]
    [HarmonyPrefix]
    private static bool MeshCacheController_DrawOverlayEffect_Prefix(MeshCacheController __instance, Material material, MaterialPropertyBlock materialProperties)
    {
        if (!_enabled || __instance == null) return true;
        if (material == null || __instance.meshCache == null || __instance.meshCache.Count <= 0)
        {
            return false;
        }

        __instance.RebuildCacheIfNeeded();

        var cache = __instance.meshCache;
        var count = cache.Count;
        for (var i = 0; i < count; i++)
        {
            var entry = cache[i];
            if (entry.r == null || !__instance.RenderOverlay(entry.r) || entry.t == null || !entry.t.gameObject.activeInHierarchy)
            {
                continue;
            }

            var mesh = entry.mesh;
            var materials = entry.materials;
            if (mesh == null || mesh.vertexCount <= 0 || materials == null)
            {
                continue;
            }

            var subMeshCount = mesh.subMeshCount;
            var limit = subMeshCount < materials.Length ? subMeshCount : materials.Length;
            var layer = entry.r.gameObject.layer;
            var matrix = entry.t.localToWorldMatrix;

            for (var s = 0; s < limit; s++)
            {
                var mat = materials[s];
                if (mat != null && mat.renderQueue <= 2000)
                {
                    Graphics.DrawMesh(mesh, matrix, material, layer, null, s, materialProperties, false, false, false);
                }
            }
        }

        OverlayAllocsAvoided++;
        return false;
    }

    [HarmonyPatch(typeof(AirshipGunEffectControls), nameof(AirshipGunEffectControls.LateUpdate))]
    [HarmonyPrefix]
    private static bool AirshipGunEffectControls_LateUpdate_Prefix(AirshipGunEffectControls __instance)
    {
        if (!_enabled || __instance == null) return true;
        if (__instance.decreaseWithAmmoState == null || __instance.gunAnimation == null)
        {
            return false;
        }

        var id = __instance.GetInstanceID();
        if (!_gunAnimCache.TryGetValue(id, out var anim) || anim == null)
        {
            anim = __instance.gunAnimation.GetComponent<Animation>();
            _gunAnimCache[id] = anim;
        }

        if (anim == null) return false;

        var state = anim[__instance.decreaseWithAmmoState.name];
        if (state == null) return false;

        var diff = Mathf.Clamp01(__instance.targetNormalizeTime) - state.normalizedTime;
        if ((__instance.targetNormalizeTime == 0f && diff < 0f) || diff > 0f)
        {
            state.speed = diff * 30f;
        }
        else
        {
            state.speed = 0f;
        }

        GunLateUpdatesCached++;
        return false;
    }

    [HarmonyPatch(typeof(AirshipGunEffectControls), nameof(AirshipGunEffectControls.Update))]
    [HarmonyPrefix]
    private static bool AirshipGunEffectControls_Update_Prefix(AirshipGunEffectControls __instance)
    {
        if (!_enabled || __instance == null) return true;
        if (Mission.Instance == null || !Mission.Instance.MatchInProgress) return true;

        if (TryGetCameraInfo(out var camPos, out _) && (__instance.transform.position - camPos).sqrMagnitude > GunGlowThrottleSqrDist)
        {
            if (((Time.frameCount + __instance.GetInstanceID()) & 3) != 0)
            {
                GunGlowUpdatesThrottled++;
                return false;
            }
        }

        return true;
    }

    [HarmonyPatch(typeof(PlayerAirshipAssetBehaviour), nameof(PlayerAirshipAssetBehaviour.Update))]
    [HarmonyPrefix]
    private static bool PlayerAirshipAssetBehaviour_Update_Prefix(PlayerAirshipAssetBehaviour __instance)
    {
        if (!_enabled || __instance == null) return true;

        // Intercept the 0.1s lightCullingTimer block before original Update() so we never allocate
        // a fresh Comparison<LightEffect> delegate and can relax the cadence for distant ships.
        if (__instance.lightCullingTimer + Time.deltaTime <= 0.1f)
        {
            return true;
        }

        __instance.lightCullingTimer = 0f;
        var id = __instance.GetInstanceID();
        var now = Time.time;

        if (_nextLightCullTime.TryGetValue(id, out var nextTime) && now < nextTime)
        {
            LightCullsSkipped++;
            return true;
        }

        var isDistant = __instance.ship != null
            && !__instance.ship.IsLocalShip
            && TryGetCameraInfo(out var camPos, out _)
            && (__instance.transform.position - camPos).sqrMagnitude > DistantShipSqrDist;

        _nextLightCullTime[id] = now + (isDistant ? 0.3f : 0.1f);

        var lights = __instance.culledLights;
        if (lights != null && lights.Count > 0)
        {
            if (!_lightComparerCache.TryGetValue(id, out var comparer))
            {
                comparer = __instance.CompareLightPriority;
                _lightComparerCache[id] = comparer;
            }

            lights.Sort(comparer);
            for (var i = 0; i < lights.Count; i++)
            {
                var lightEffect = lights[i];
                if (lightEffect != null && lightEffect.enabled && lightEffect.gameObject.activeInHierarchy)
                {
                    lightEffect.UpdateDistanceCulling();
                }
            }
        }

        return true;
    }

    [HarmonyPatch(typeof(LightEffect), nameof(LightEffect.UpdateDistanceCulling))]
    [HarmonyPrefix]
    private static bool LightEffect_UpdateDistanceCulling_Prefix(LightEffect __instance)
    {
        if (!_enabled || __instance == null) return true;
        if (!__instance.cullByDistance || __instance.light == null) return false;

        if (!__instance.ParentControlsCulling && ((Time.frameCount + __instance.GetInstanceID()) % 6) != 0)
        {
            LightCullsSkipped++;
            return false;
        }

        if (!__instance.ignoreLightQaulitySetting && TryGetCameraInfo(out var camPos, out _))
        {
            if ((__instance.transform.position - camPos).sqrMagnitude > FarLightCullSqrDist)
            {
                __instance.light.enabled = false;
                LightCullsSkipped++;
                return false;
            }
        }

        return true;
    }

    [HarmonyPatch(typeof(AirshipAssetBehaviour), nameof(AirshipAssetBehaviour.UpdateBalloonBlend))]
    [HarmonyPrefix]
    private static bool AirshipAssetBehaviour_UpdateBalloonBlend_Prefix(AirshipAssetBehaviour __instance, ref float deltaTime)
    {
        if (!_enabled || __instance == null) return true;
        if (__instance.interpolatedBalloonHealth == __instance.targetBalloonHealth) return false;

        if (__instance.ship != null && !__instance.ship.IsLocalShip && TryGetCameraInfo(out var camPos, out _))
        {
            if ((__instance.transform.position - camPos).sqrMagnitude > DistantShipSqrDist)
            {
                __instance.balloonDeltaTime += deltaTime;
                if (((Time.frameCount + __instance.GetInstanceID()) & 3) != 0)
                {
                    BalloonBlendsThrottled++;
                    return false;
                }

                deltaTime = __instance.balloonDeltaTime;
                __instance.balloonDeltaTime = 0f;
            }
        }

        return true;
    }

    [HarmonyPatch(typeof(SineFlag), nameof(SineFlag.LateUpdate))]
    [HarmonyPrefix]
    private static bool SineFlag_LateUpdate_Prefix(SineFlag __instance)
    {
        if (!_enabled || __instance == null) return true;

        if (__instance.ship != null && !__instance.ship.IsLocalShip && TryGetCameraInfo(out var camPos, out _))
        {
            var t = __instance.localTransform != null ? __instance.localTransform : __instance.transform;
            var pos = t.position;
            var sqrDist = (pos - camPos).sqrMagnitude;

            if (sqrDist > FlagSkipSqrDist || (sqrDist > FlagThrottleSqrDist && ((Time.frameCount + __instance.GetInstanceID()) % 3) != 0))
            {
                if (__instance.localTransform != null)
                {
                    __instance.lastPosition = pos;
                }
                FlagUpdatesThrottled++;
                return false;
            }
        }

        return true;
    }

    [HarmonyPatch(typeof(ShipAssetBehaviour), nameof(ShipAssetBehaviour.Update))]
    [HarmonyPrefix]
    private static bool ShipAssetBehaviour_Update_Prefix(ShipAssetBehaviour __instance)
    {
        if (!_enabled || __instance == null) return true;

        __instance.RebuildCacheIfNeeded();

        if (!__instance.collideLastUpdate && __instance.scrapeTimer > 1f)
        {
            __instance.StopScrapeEffect();
        }
        else
        {
            __instance.collideLastUpdate = false;
            __instance.scrapeTimer += Time.deltaTime;
        }

        var statusEffects = __instance.statusEffects;
        if (statusEffects != null)
        {
            var armorHealth = __instance.ArmorHealth;
            var bucket = armorHealth == 0f ? 0 : (armorHealth < 0.5f ? 1 : 2);
            var id = __instance.GetInstanceID();

            if (!_armorStatusCache.TryGetValue(id, out var prev) || prev.StatusEffects != statusEffects || prev.Bucket != bucket)
            {
                if (bucket == 0)
                {
                    statusEffects.StartAll("DestroyedArmor", default(KeyValuePair<EffectParameterOptions, float>));
                    statusEffects.EndAll("DamagedArmor");
                }
                else if (bucket == 1)
                {
                    statusEffects.EndAll("DestroyedArmor");
                    statusEffects.StartAll("DamagedArmor", default(KeyValuePair<EffectParameterOptions, float>));
                }
                else
                {
                    statusEffects.EndAll("DestroyedArmor");
                    statusEffects.EndAll("DamagedArmor");
                }

                _armorStatusCache[id] = new ArmorStatusState { StatusEffects = statusEffects, Bucket = bucket };
            }
            else
            {
                ArmorStatusAllocsAvoided++;
            }
        }

        if (__instance.nightOnly != null)
        {
            var isNight = Muse.Environment.SkyLighting.EnvironmentConfig.IsNight;
            if (__instance.nightOnly.activeSelf != isNight)
            {
                __instance.nightOnly.SetActive(isNight);
            }
        }

        return false;
    }

    [HarmonyPatch(typeof(ShipAssetBehaviour), nameof(ShipAssetBehaviour.LoadDamageEffects))]
    [HarmonyPostfix]
    private static void ShipAssetBehaviour_LoadDamageEffects_Postfix(ShipAssetBehaviour __instance)
    {
        if (__instance != null)
        {
            _armorStatusCache.Remove(__instance.GetInstanceID());
        }
    }

    [HarmonyPatch(typeof(UIRepairComponentView), nameof(UIRepairComponentView.LateUpdate))]
    [HarmonyPrefix]
    private static bool UIRepairComponentView_LateUpdate_Prefix(UIRepairComponentView __instance)
    {
        if (!_enabled || __instance == null) return true;

        var local = NetworkedPlayer.Local;
        var currentShip = local != null ? local.CurrentShip : null;
        if (!UIRepairComponentView.instance.root.Activated
            || local == null
            || currentShip == null
            || LocalCharacterMotion.Instance == null)
        {
            __instance.HideInspector();
            __instance.lastInRangeRepairable = null;
            __instance.inRangeRepairable = null;
            __instance.inRangeHelm = null;
            __instance.hullComponent = null;
            return false;
        }

        if (__instance.hullComponent == null
            || !__instance.hullComponent.enabled
            || !__instance.hullComponent.gameObject.activeInHierarchy)
        {
            __instance.reAcquireHull = true;
        }

        var repairables = currentShip.Repairables;
        if (__instance.reAcquireHull)
        {
            for (var i = 0; i < repairables.Count; i++)
            {
                var r = repairables[i];
                if (r.Type == LocalShipPartType.Hull)
                {
                    __instance.hullComponent = r as Hull;
                    if (__instance.hullComponent != null)
                    {
                        __instance.reAcquireHull = false;
                        break;
                    }
                }
            }
        }

        var motion = LocalCharacterMotion.Instance;
        var onRepair = motion.OnRepair;
        if (onRepair != null)
        {
            if (onRepair != _lastRepairCollider)
            {
                _lastRepairCollider = onRepair;
                _cachedRepairable = onRepair.GetComponent<Repairable>();
            }
            __instance.inRangeRepairable = _cachedRepairable;
        }
        else
        {
            __instance.inRangeRepairable = null;
            var onHelm = motion.OnHelm;
            if (onHelm != null)
            {
                if (onHelm != _lastHelmCollider)
                {
                    _lastHelmCollider = onHelm;
                    _cachedHelm = onHelm.GetComponent<UsablePart>();
                }
                __instance.inRangeHelm = _cachedHelm;
            }
            else
            {
                __instance.inRangeHelm = null;
            }
        }

        _repairIndicatorScratch.Clear();
        var inRange = __instance.inRangeRepairable;
        var threshold = RepairComponentView.DISPLAY_THRESHOLD;
        for (var i = 0; i < repairables.Count; i++)
        {
            var r = repairables[i];
            if (inRange != null && r == inRange)
            {
                continue;
            }
            if (r.NormalizedHealth < threshold)
            {
                _repairIndicatorScratch.Add(r);
            }
        }
        __instance.DrawIndicators(_repairIndicatorScratch);

        if (UIManager.CharacterInputMode == CharacterInputMode.Player)
        {
            UsablePart target = __instance.inRangeRepairable != null
                ? (UsablePart)__instance.inRangeRepairable
                : __instance.inRangeHelm;
            __instance.DrawInspector(target);
        }
        else
        {
            __instance.HideInspector();
        }

        __instance.lastInRangeRepairable = __instance.inRangeRepairable;
        RepairViewAllocsAvoided++;
        return false;
    }

    [HarmonyPatch(typeof(Mission), nameof(Mission.OnDisable))]
    [HarmonyPatch(typeof(ShipRegistry), nameof(ShipRegistry.Clear))]
    [HarmonyPostfix]
    private static void OnMatchEndedOrCleared()
    {
        ClearCaches();
    }
}
