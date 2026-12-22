using HarmonyLib;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace BuffKit.Performance;

/// <summary>
/// Reduces per-frame CPU and GC overhead that scales with the number of active airships in a match:
/// eliminates per-frame array/delegate/LINQ allocations (including ShipAssetBehaviour armor status transitions
/// and UIRepairComponentView filtering), caches AnimationState/Collider lookups and Shader property IDs,
/// fast-paths idle Repairable.LateUpdate calls, uses sqrMagnitude light sorting,
/// and throttles/culls distant non-local airship visuals (LODs, detail meshes, particles, animations,
/// lights, flags, decals, balloon blends, gun glow).
/// </summary>
[HarmonyPatch]
public static class MatchAirshipOptimizer
{
    private const float DistantShipSqrDist = 180f * 180f;
    private const float GunGlowThrottleSqrDist = 200f * 200f;
    private const float FarLightCullSqrDist = 150f * 150f;
    private const float FlagThrottleSqrDist = 120f * 120f;
    private const float FlagSkipSqrDist = 300f * 300f;
    private const float DecalCullSqrDist = 200f * 200f;
    private const float DecalBehindCullMinSqrDist = 45f * 45f;
    private const float BlendshapeDecalThrottleSqrDist = 140f * 140f;
    private const float ShipCullIntervalSeconds = 0.25f;
    private const float DistantLodSqrDist = 180f * 180f;
    private const float DistantDetailCullSqrDist = 220f * 220f;
    private const float DistantParticlePauseSqrDist = 220f * 220f;
    private const float DistantAnimCullSqrDist = 200f * 200f;
    private const float BehindCamCullMinSqrDist = 80f * 80f;
    private const float MaxDetailRendererSizeSqr = 2.5f * 2.5f;

    private static bool _enabled = true;

    internal static bool Enabled => _enabled;

    internal static long OverlayAllocsAvoided { get; private set; }
    internal static long GunLateUpdatesCached { get; private set; }
    internal static long GunGlowUpdatesThrottled { get; private set; }
    internal static long LightCullsSkipped { get; private set; }
    internal static long BalloonBlendsThrottled { get; private set; }
    internal static long FlagUpdatesThrottled { get; private set; }
    internal static long ArmorStatusAllocsAvoided { get; private set; }
    internal static long NpcStatusAllocsAvoided { get; private set; }
    internal static long RepairViewAllocsAvoided { get; private set; }
    internal static long RepairableLateUpdatesSkipped { get; private set; }
    internal static long DecalsCulled { get; private set; }
    internal static int PeakLodsForced { get; private set; }
    internal static int PeakDetailRenderersCulled { get; private set; }
    internal static int PeakParticlesPaused { get; private set; }
    internal static int PeakAnimationsCulled { get; private set; }
    internal static int PeakShipLightsCulled { get; private set; }

    private struct ArmorStatusState
    {
        public CompositeEffectSet StatusEffects;
        public int Bucket; // 0 = Destroyed (ArmorHealth == 0f), 1 = Damaged (< 0.5f), 2 = Healthy (>= 0.5f)
    }

    private sealed class NpcEffectState
    {
        public CompositeEffectSet HullEffects;
        public CompositeEffectSet BalloonEffects;
        public sbyte HullFire = -1;
        public sbyte BalloonFire = -1;
        public sbyte BalloonDamage = -1;
    }

    private struct GunAnimStateEntry
    {
        public Animation Anim;
        public AnimationState State;
        public AnimationState SourceState;
    }

    private sealed class ShipCullState
    {
        public Ship Ship;
        public LODGroup[] LodGroups;
        public MeshRenderer[] DetailRenderers;
        public ParticleSystem[] ParticleSystems;
        public Animation[] Animations;
        public Light[] NonDirectionalLights;
        public readonly List<MeshRenderer> CulledRenderers = new();
        public readonly List<ParticleSystem> PausedParticles = new();
        public readonly List<Animation> DisabledAnimations = new();
        public readonly List<Light> DisabledLights = new();
        public bool IsLodForced;
        public bool IsDetailsCulled;
        public bool IsParticlesPaused;
        public bool IsAnimationsCulled;
        public bool IsLightsCulled;
    }

    private static int _cachedCamFrame = -1;
    private static bool _cachedHasCam;
    private static Vector3 _cachedCamPos;
    private static Vector3 _cachedCamForward;

    private static int _propExtraEmissionColor;
    private static int _propEdgeEmissionColor;
    private static int _propEdgePower;

    private static Vector3 _lightSortCamPos;
    private static readonly Comparison<LightEffect> _lightSqrDistComparer = CompareLightSqrDistance;

    private static readonly Dictionary<int, GunAnimStateEntry> _gunAnimStateCache = new();
    private static readonly Dictionary<int, float> _nextLightCullTime = new();
    private static readonly Dictionary<int, ArmorStatusState> _armorStatusCache = new();
    private static readonly Dictionary<int, NpcEffectState> _npcEffectCache = new();
    private static readonly Dictionary<int, ShipCullState> _shipCullStates = new();
    private static readonly List<int> _staleShipIds = new();
    private static float _nextShipCullTime;
    private static readonly List<Repairable> _repairIndicatorScratch = new(16);
    private static Collider _lastRepairCollider;
    private static Repairable _cachedRepairable;
    private static Collider _lastHelmCollider;
    private static UsablePart _cachedHelm;

    private static void Prepare()
    {
        PerformanceSettings.EnsureRegistered();
    }

    internal static void RegisterSettings()
    {
        Settings.Settings.Instance.AddEntry("performance", "performance/optimize airships", OnEnabledChanged, _enabled);
    }

    private static void OnEnabledChanged(bool value)
    {
        _enabled = value;
        if (!_enabled)
        {
            RestoreAllShipCullStates();
        }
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
        NpcStatusAllocsAvoided = 0;
        RepairViewAllocsAvoided = 0;
        RepairableLateUpdatesSkipped = 0;
        DecalsCulled = 0;
        PeakLodsForced = 0;
        PeakDetailRenderersCulled = 0;
        PeakParticlesPaused = 0;
        PeakAnimationsCulled = 0;
        PeakShipLightsCulled = 0;
    }

    internal static void ClearCaches()
    {
        RestoreAllShipCullStates();
        _shipCullStates.Clear();
        _staleShipIds.Clear();
        _nextShipCullTime = 0f;
        _gunAnimStateCache.Clear();
        _nextLightCullTime.Clear();
        _armorStatusCache.Clear();
        _npcEffectCache.Clear();
        _repairIndicatorScratch.Clear();
        _lastRepairCollider = null;
        _cachedRepairable = null;
        _lastHelmCollider = null;
        _cachedHelm = null;
    }

    private static void EnsureShaderPropertyIds()
    {
        if (_propExtraEmissionColor == 0)
        {
            _propExtraEmissionColor = Shader.PropertyToID("_ExtraEmissionColor");
            _propEdgeEmissionColor = Shader.PropertyToID("_EdgeEmissionColor");
            _propEdgePower = Shader.PropertyToID("_EdgePower");
        }
    }

    private static int CompareLightSqrDistance(LightEffect a, LightEffect b)
    {
        var sqrA = a != null ? (a.transform.position - _lightSortCamPos).sqrMagnitude : float.MaxValue;
        var sqrB = b != null ? (b.transform.position - _lightSortCamPos).sqrMagnitude : float.MaxValue;
        return sqrA.CompareTo(sqrB);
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
        var sourceState = __instance.decreaseWithAmmoState;
        if (sourceState == null || __instance.gunAnimation == null)
        {
            return false;
        }

        var id = __instance.GetInstanceID();
        if (!_gunAnimStateCache.TryGetValue(id, out var entry)
            || entry.Anim == null
            || entry.State == null
            || !ReferenceEquals(entry.SourceState, sourceState))
        {
            var anim = entry.Anim != null ? entry.Anim : __instance.gunAnimation.GetComponent<Animation>();
            var state = anim != null ? anim[sourceState.name] : null;
            entry = new GunAnimStateEntry { Anim = anim, State = state, SourceState = sourceState };
            _gunAnimStateCache[id] = entry;
        }

        if (entry.State == null) return false;

        var diff = Mathf.Clamp01(__instance.targetNormalizeTime) - entry.State.normalizedTime;
        var desiredSpeed = ((__instance.targetNormalizeTime == 0f && diff < 0f) || diff > 0f) ? diff * 30f : 0f;
        if (entry.State.speed != desiredSpeed)
        {
            entry.State.speed = desiredSpeed;
        }

        GunLateUpdatesCached++;
        return false;
    }

    [HarmonyPatch(typeof(AirshipGunEffectControls), nameof(AirshipGunEffectControls.Update))]
    [HarmonyPrefix]
    private static bool AirshipGunEffectControls_Update_Prefix(AirshipGunEffectControls __instance)
    {
        if (!_enabled || __instance == null) return true;

        var fireProof = __instance.fireProofEffectSystem;
        if (__instance.fireProofStarted && fireProof != null)
        {
            if (__instance.playFireProofTimer == 0f && !fireProof.IsPlaying)
            {
                fireProof.StartAll(default(KeyValuePair<EffectParameterOptions, float>));
            }
            __instance.playFireProofTimer += Time.deltaTime;
            if (__instance.playFireProofTimer > 1f)
            {
                __instance.fireProofStarted = false;
                fireProof.EndAll();
            }
        }

        if (!__instance.HeatGlowEnabled
            && __instance.glowStrength == 0f
            && __instance.lastGlowStrength == 0f
            && !__instance.endAdditiveGlow
            && __instance.additiveGlowStrength == __instance.lastAdditiveGlowStrength)
        {
            var idleReloadState = __instance.onReloadEffectState;
            if (idleReloadState != null)
            {
                var normTime = idleReloadState.normalizedTime;
                if (__instance.preReloadTime != 0f && normTime != 0f && normTime < __instance.preReloadTime)
                {
                    idleReloadState.normalizedTime = __instance.preReloadTime;
                    normTime = idleReloadState.normalizedTime;
                }
                __instance.preReloadTime = normTime;
            }
            return false;
        }

        if (Mission.Instance != null && Mission.Instance.MatchInProgress
            && TryGetCameraInfo(out var camPos, out _)
            && (__instance.transform.position - camPos).sqrMagnitude > GunGlowThrottleSqrDist
            && ((Time.frameCount + __instance.GetInstanceID()) & 3) != 0)
        {
            GunGlowUpdatesThrottled++;
            return false;
        }

        if (__instance.HeatGlowEnabled)
        {
            var noise = Noise.SimplexNoise2(AirshipGunEffectControls.glowSpeed * Time.time, __instance.offset);
            __instance.glowStrength = Mathf.MoveTowards(__instance.glowStrength, 1f + noise * 2f, Time.deltaTime);
        }
        else if (__instance.glowStrength != 0f)
        {
            __instance.glowStrength = Mathf.MoveTowards(__instance.glowStrength, 0f, Time.deltaTime);
            __instance.lastAdditiveGlowStrength = 0f;
        }

        if (__instance.glowStrength != __instance.lastGlowStrength)
        {
            EnsureShaderPropertyIds();
            __instance.lastGlowStrength = __instance.glowStrength;
            var emission = AirshipGunEffectControls.heatGlow * __instance.glowStrength;
            var edge = AirshipGunEffectControls.heatEdgeGlow * __instance.glowStrength;
            var edgePower = AirshipGunEffectControls.edgeGlowPower;

            var gunMats = __instance.gunMaterialInstances;
            if (gunMats != null)
            {
                for (var i = 0; i < gunMats.Count; i++)
                {
                    var mat = gunMats[i];
                    if (mat != null)
                    {
                        mat.SetColor(_propExtraEmissionColor, emission);
                        mat.SetColor(_propEdgeEmissionColor, edge);
                        mat.SetFloat(_propEdgePower, edgePower);
                    }
                }
            }

            var decMats = __instance.decoratorMaterialInstances;
            if (decMats != null)
            {
                for (var i = 0; i < decMats.Count; i++)
                {
                    var mat = decMats[i];
                    if (mat != null)
                    {
                        mat.SetColor(_propExtraEmissionColor, emission);
                        mat.SetColor(_propEdgeEmissionColor, edge);
                        mat.SetFloat(_propEdgePower, edgePower);
                    }
                }
            }
        }

        if (__instance.endAdditiveGlow)
        {
            __instance.additiveGlowStrength = Mathf.MoveTowards(__instance.additiveGlowStrength, 0f, Time.deltaTime * __instance.endAdditiveGlowSpeed);
            __instance.endAdditiveGlow = __instance.additiveGlowStrength != 0f;
        }

        if (__instance.additiveGlowStrength != __instance.lastAdditiveGlowStrength)
        {
            __instance.lastAdditiveGlowStrength = __instance.additiveGlowStrength;
            if (__instance.glowParts && __instance.gunMaterialInstances != null)
            {
                EnsureShaderPropertyIds();
                var emission = AirshipGunEffectControls.heatGlow * __instance.additiveGlowStrength;
                var edge = AirshipGunEffectControls.heatEdgeGlow * __instance.additiveGlowStrength;
                var edgePower = AirshipGunEffectControls.edgeGlowPower;
                var gunMats = __instance.gunMaterialInstances;
                for (var i = 0; i < gunMats.Count; i++)
                {
                    var mat = gunMats[i];
                    if (mat != null && mat.name.Contains("GlowPart"))
                    {
                        mat.SetColor(_propExtraEmissionColor, emission);
                        mat.SetColor(_propEdgeEmissionColor, edge);
                        mat.SetFloat(_propEdgePower, edgePower);
                    }
                }
            }
        }

        var reloadState = __instance.onReloadEffectState;
        if (reloadState != null)
        {
            var normTime = reloadState.normalizedTime;
            if (__instance.preReloadTime != 0f && normTime != 0f && normTime < __instance.preReloadTime)
            {
                reloadState.normalizedTime = __instance.preReloadTime;
                normTime = reloadState.normalizedTime;
            }
            __instance.preReloadTime = normTime;
        }

        return false;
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

        var hasCam = TryGetCameraInfo(out var camPos, out _);
        var isDistant = __instance.ship != null
            && !__instance.ship.IsLocalShip
            && hasCam
            && (__instance.transform.position - camPos).sqrMagnitude > DistantShipSqrDist;

        _nextLightCullTime[id] = now + (isDistant ? 0.3f : 0.1f);

        var lights = __instance.culledLights;
        if (lights != null && lights.Count > 0)
        {
            _lightSortCamPos = hasCam ? camPos : CameraControl.TargetPosition;
            lights.Sort(_lightSqrDistComparer);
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

    private static NpcEffectState GetNpcEffectState(int id)
    {
        if (!_npcEffectCache.TryGetValue(id, out var state))
        {
            state = new NpcEffectState();
            _npcEffectCache[id] = state;
        }
        return state;
    }

    private static bool CheckAndUpdateNpcEffect(
        CompositeEffectSet effectSet,
        bool active,
        ref CompositeEffectSet cachedSet,
        ref sbyte cachedState)
    {
        if (effectSet == null) return false;

        var next = (sbyte)(active ? 1 : 0);
        if (cachedSet == effectSet && cachedState == next)
        {
            NpcStatusAllocsAvoided++;
            return false;
        }

        cachedSet = effectSet;
        cachedState = next;
        return true;
    }

    [HarmonyPatch(typeof(NPCAirshipAssetBehaviour), nameof(NPCAirshipAssetBehaviour.HullFireEffect), new[] { typeof(bool) })]
    [HarmonyPrefix]
    private static bool NPCAirshipAssetBehaviour_HullFireEffect_Prefix(NPCAirshipAssetBehaviour __instance, bool isIgnited)
    {
        if (!_enabled || __instance == null) return true;
        var state = GetNpcEffectState(__instance.GetInstanceID());
        return CheckAndUpdateNpcEffect(__instance.hullStatusEffect, isIgnited, ref state.HullEffects, ref state.HullFire);
    }

    [HarmonyPatch(typeof(NPCAirshipAssetBehaviour), nameof(NPCAirshipAssetBehaviour.BalloonFireEffect), new[] { typeof(bool) })]
    [HarmonyPrefix]
    private static bool NPCAirshipAssetBehaviour_BalloonFireEffect_Prefix(NPCAirshipAssetBehaviour __instance, bool isIgnited)
    {
        if (!_enabled || __instance == null) return true;
        var state = GetNpcEffectState(__instance.GetInstanceID());
        return CheckAndUpdateNpcEffect(__instance.balloonStatusEffects, isIgnited, ref state.BalloonEffects, ref state.BalloonFire);
    }

    [HarmonyPatch(typeof(NPCAirshipAssetBehaviour), nameof(NPCAirshipAssetBehaviour.BalloonDamageEffect), new[] { typeof(bool) })]
    [HarmonyPrefix]
    private static bool NPCAirshipAssetBehaviour_BalloonDamageEffect_Prefix(NPCAirshipAssetBehaviour __instance, bool hasNoHealth)
    {
        if (!_enabled || __instance == null) return true;
        var state = GetNpcEffectState(__instance.GetInstanceID());
        return CheckAndUpdateNpcEffect(__instance.balloonStatusEffects, hasNoHealth, ref state.BalloonEffects, ref state.BalloonDamage);
    }

    [HarmonyPatch(typeof(NPCAirshipAssetBehaviour), nameof(NPCAirshipAssetBehaviour.LoadDamageEffects))]
    [HarmonyPostfix]
    private static void NPCAirshipAssetBehaviour_LoadDamageEffects_Postfix(NPCAirshipAssetBehaviour __instance)
    {
        if (__instance != null)
        {
            _npcEffectCache.Remove(__instance.GetInstanceID());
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

    [HarmonyPatch(typeof(Repairable), nameof(Repairable.LateUpdate))]
    [HarmonyPrefix]
    private static bool Repairable_LateUpdate_Prefix(Repairable __instance)
    {
        if (!_enabled || __instance == null) return true;

        var status = __instance.Status;
        if ((status == null || status.summedStrengths == null || status.summedStrengths.Count == 0)
            && __instance.buffEffectRamp <= 0f
            && __instance.sprayEffectRamp <= 0f
            && __instance.armorBuffEffectRamp <= 0f
            && !__instance.wasArmorBuffed)
        {
            var fx = __instance.repairEffectControls;
            if (fx == null || (!fx.IsAutomatonActive && fx.attachedEquipmentEffectInstance == null))
            {
                RepairableLateUpdatesSkipped++;
                return false;
            }
        }

        return true;
    }

    [HarmonyPatch(typeof(CustomFlag_PerlinNoise), nameof(CustomFlag_PerlinNoise.Update))]
    [HarmonyPrefix]
    private static bool CustomFlag_PerlinNoise_Update_Prefix(CustomFlag_PerlinNoise __instance)
    {
        if (!_enabled || __instance == null) return true;
        if (__instance.renderer == null || !__instance.renderer.isVisible) return false;

        if (TryGetCameraInfo(out var camPos, out _))
        {
            var sqrDist = (__instance.transform.position - camPos).sqrMagnitude;
            if (sqrDist > FlagSkipSqrDist || (sqrDist > FlagThrottleSqrDist && ((Time.frameCount + __instance.GetInstanceID()) % 3) != 0))
            {
                FlagUpdatesThrottled++;
                return false;
            }
        }

        return true;
    }

    [HarmonyPatch(typeof(DecalProjector), nameof(DecalProjector.LateUpdate))]
    [HarmonyPrefix]
    private static bool DecalProjector_LateUpdate_Prefix(DecalProjector __instance)
    {
        if (!_enabled || __instance == null) return true;
        if (__instance.decalMesh == null || __instance.decalMaterial == null || __instance.projectOn == null) return false;

        if (TryGetCameraInfo(out var camPos, out var camForward))
        {
            var delta = __instance.projectOn.position - camPos;
            var sqrDist = delta.sqrMagnitude;
            if (sqrDist > DecalCullSqrDist || (sqrDist > DecalBehindCullMinSqrDist && Vector3.Dot(delta, camForward) < 0f))
            {
                DecalsCulled++;
                return false;
            }
        }

        return true;
    }

    [HarmonyPatch(typeof(BlendshapeDecalProjector), nameof(BlendshapeDecalProjector.LateUpdate))]
    [HarmonyPrefix]
    private static bool BlendshapeDecalProjector_LateUpdate_Prefix(BlendshapeDecalProjector __instance)
    {
        if (!_enabled || __instance == null) return true;
        if (__instance.projectOn == null) return true;

        if (TryGetCameraInfo(out var camPos, out var camForward))
        {
            var delta = __instance.projectOn.position - camPos;
            var sqrDist = delta.sqrMagnitude;
            if (sqrDist > DecalCullSqrDist || (sqrDist > DecalBehindCullMinSqrDist && Vector3.Dot(delta, camForward) < 0f))
            {
                DecalsCulled++;
                return false;
            }

            if (__instance.needsMeshUpdate && sqrDist > BlendshapeDecalThrottleSqrDist && ((Time.frameCount + __instance.GetInstanceID()) & 3) != 0)
            {
                if (__instance.decalMesh != null && __instance.decalMaterial != null)
                {
                    Graphics.DrawMesh(__instance.decalMesh, __instance.projectOn.localToWorldMatrix * __instance.projectionToLocal, __instance.decalMaterial, 0);
                }
                DecalsCulled++;
                return false;
            }
        }

        return true;
    }

    private static ShipCullState BuildShipCullState(Ship ship)
    {
        var lodGroups = ship.GetComponentsInChildren<LODGroup>(true);
        var lodControlled = new HashSet<Renderer>();
        var validLodGroups = new List<LODGroup>(lodGroups.Length);
        for (var i = 0; i < lodGroups.Length; i++)
        {
            var lg = lodGroups[i];
            if (lg == null) continue;
            var lods = lg.GetLODs();
            for (var j = 0; j < lods.Length; j++)
            {
                var renderers = lods[j].renderers;
                if (renderers == null) continue;
                for (var k = 0; k < renderers.Length; k++)
                {
                    if (renderers[k] != null)
                    {
                        lodControlled.Add(renderers[k]);
                    }
                }
            }

            if (lg.lodCount > 1 && lods.Length >= lg.lodCount)
            {
                var lowestRenderers = lods[lg.lodCount - 1].renderers;
                var hasLowestRenderer = false;
                if (lowestRenderers != null)
                {
                    for (var k = 0; k < lowestRenderers.Length; k++)
                    {
                        if (lowestRenderers[k] != null)
                        {
                            hasLowestRenderer = true;
                            break;
                        }
                    }
                }

                if (hasLowestRenderer)
                {
                    validLodGroups.Add(lg);
                }
            }
        }

        var allMeshRenderers = ship.GetComponentsInChildren<MeshRenderer>(true);
        var detailList = new List<MeshRenderer>(allMeshRenderers.Length);
        for (var i = 0; i < allMeshRenderers.Length; i++)
        {
            var r = allMeshRenderers[i];
            if (r == null || lodControlled.Contains(r) || !r.enabled || !r.gameObject.activeInHierarchy) continue;

            var sizeSqr = r.bounds.size.sqrMagnitude;
            if (sizeSqr <= 0.001f || sizeSqr > MaxDetailRendererSizeSqr) continue;

            var mf = r.GetComponent<MeshFilter>();
            if (mf != null && mf.sharedMesh != null)
            {
                var meshSizeSqr = Vector3.Scale(mf.sharedMesh.bounds.size, r.transform.lossyScale).sqrMagnitude;
                if (meshSizeSqr <= 0.001f || meshSizeSqr > MaxDetailRendererSizeSqr) continue;
            }

            detailList.Add(r);
        }

        var animations = ship.GetComponentsInChildren<Animation>(true);
        if (!(ship is StaticUnit || ship.isBoss))
        {
            for (var i = 0; i < animations.Length; i++)
            {
                var anim = animations[i];
                if (anim != null && anim.cullingType == AnimationCullingType.AlwaysAnimate)
                {
                    anim.cullingType = AnimationCullingType.BasedOnRenderers;
                }
            }
        }

        var allLights = ship.GetComponentsInChildren<Light>(true);
        var lightList = new List<Light>(allLights.Length);
        for (var i = 0; i < allLights.Length; i++)
        {
            var l = allLights[i];
            if (l != null && l.type != LightType.Directional)
            {
                lightList.Add(l);
            }
        }

        return new ShipCullState
        {
            Ship = ship,
            LodGroups = validLodGroups.ToArray(),
            DetailRenderers = detailList.ToArray(),
            ParticleSystems = ship.GetComponentsInChildren<ParticleSystem>(true),
            Animations = animations,
            NonDirectionalLights = lightList.ToArray()
        };
    }

    private static void RestoreShipCullState(ShipCullState state)
    {
        if (state.IsLodForced)
        {
            for (var i = 0; i < state.LodGroups.Length; i++)
            {
                var lg = state.LodGroups[i];
                if (lg != null) lg.ForceLOD(-1);
            }
            state.IsLodForced = false;
        }

        if (state.IsDetailsCulled)
        {
            for (var i = 0; i < state.CulledRenderers.Count; i++)
            {
                var r = state.CulledRenderers[i];
                if (r != null) r.enabled = true;
            }
            state.CulledRenderers.Clear();
            state.IsDetailsCulled = false;
        }

        if (state.IsParticlesPaused)
        {
            for (var i = 0; i < state.PausedParticles.Count; i++)
            {
                var ps = state.PausedParticles[i];
                if (ps != null) ps.Play(false);
            }
            state.PausedParticles.Clear();
            state.IsParticlesPaused = false;
        }

        if (state.IsAnimationsCulled)
        {
            for (var i = 0; i < state.DisabledAnimations.Count; i++)
            {
                var anim = state.DisabledAnimations[i];
                if (anim != null) anim.enabled = true;
            }
            state.DisabledAnimations.Clear();
            state.IsAnimationsCulled = false;
        }

        if (state.IsLightsCulled)
        {
            for (var i = 0; i < state.DisabledLights.Count; i++)
            {
                var l = state.DisabledLights[i];
                if (l != null) l.enabled = true;
            }
            state.DisabledLights.Clear();
            state.IsLightsCulled = false;
        }
    }

    private static void RestoreAllShipCullStates()
    {
        foreach (var state in _shipCullStates.Values)
        {
            RestoreShipCullState(state);
        }
    }

    private static void RestoreAndRemoveShipCullState(Ship ship)
    {
        if (ship == null) return;
        var id = ship.GetInstanceID();
        if (_shipCullStates.TryGetValue(id, out var state))
        {
            RestoreShipCullState(state);
            _shipCullStates.Remove(id);
        }
    }

    [HarmonyPatch(typeof(Mission), nameof(Mission.Update))]
    [HarmonyPostfix]
    private static void Mission_Update_Postfix(Mission __instance)
    {
        if (!_enabled || __instance == null || !__instance.MatchInProgress) return;

        var now = Time.unscaledTime;
        if (now < _nextShipCullTime) return;
        _nextShipCullTime = now + ShipCullIntervalSeconds;

        var ships = ShipRegistry.All;
        if (ships == null || ships.Count == 0) return;
        if (!TryGetCameraInfo(out var camPos, out var camForward)) return;

        var lodsForced = 0;
        var detailsCulled = 0;
        var particlesPaused = 0;
        var animsCulled = 0;
        var lightsCulled = 0;

        var localSide = NetworkedPlayer.Local != null ? NetworkedPlayer.Local.Side : -1;

        for (var i = 0; i < ships.Count; i++)
        {
            var ship = ships[i];
            if (ship == null) continue;

            var id = ship.GetInstanceID();
            if (!_shipCullStates.TryGetValue(id, out var state))
            {
                if (ship.Assets == null) continue;
                state = BuildShipCullState(ship);
                _shipCullStates[id] = state;
            }

            if (ship.IsLocalShip || ship.isBoss || (ship is StaticUnit && localSide >= 0 && ship.Side == localSide))
            {
                if (state.IsLodForced || state.IsDetailsCulled || state.IsParticlesPaused || state.IsAnimationsCulled || state.IsLightsCulled)
                {
                    RestoreShipCullState(state);
                }
                continue;
            }

            var delta = ship.transform.position - camPos;
            var sqrDist = delta.sqrMagnitude;
            var isBehind = sqrDist > BehindCamCullMinSqrDist && Vector3.Dot(delta, camForward) < 0f;

            var isObjectiveOrStatic = ship is StaticUnit || ship.isBoss;
            var wantLod = !isObjectiveOrStatic && (sqrDist > DistantLodSqrDist || isBehind);
            if (wantLod != state.IsLodForced)
            {
                for (var j = 0; j < state.LodGroups.Length; j++)
                {
                    var lg = state.LodGroups[j];
                    if (lg != null && lg.lodCount > 1)
                    {
                        lg.ForceLOD(wantLod ? lg.lodCount - 1 : -1);
                    }
                }
                state.IsLodForced = wantLod;
            }
            if (state.IsLodForced) lodsForced += state.LodGroups.Length;

            var wantDetails = !isObjectiveOrStatic && (sqrDist > DistantDetailCullSqrDist || isBehind);
            if (wantDetails != state.IsDetailsCulled)
            {
                if (wantDetails)
                {
                    state.CulledRenderers.Clear();
                    for (var j = 0; j < state.DetailRenderers.Length; j++)
                    {
                        var r = state.DetailRenderers[j];
                        if (r != null && r.enabled)
                        {
                            r.enabled = false;
                            state.CulledRenderers.Add(r);
                        }
                    }
                }
                else
                {
                    for (var j = 0; j < state.CulledRenderers.Count; j++)
                    {
                        var r = state.CulledRenderers[j];
                        if (r != null) r.enabled = true;
                    }
                    state.CulledRenderers.Clear();
                }
                state.IsDetailsCulled = wantDetails;
            }
            detailsCulled += state.CulledRenderers.Count;

            var wantParticles = sqrDist > DistantParticlePauseSqrDist || isBehind;
            if (wantParticles != state.IsParticlesPaused)
            {
                if (wantParticles)
                {
                    state.PausedParticles.Clear();
                    for (var j = 0; j < state.ParticleSystems.Length; j++)
                    {
                        var ps = state.ParticleSystems[j];
                        if (ps != null && ps.isPlaying)
                        {
                            ps.Pause(false);
                            state.PausedParticles.Add(ps);
                        }
                    }
                }
                else
                {
                    for (var j = 0; j < state.PausedParticles.Count; j++)
                    {
                        var ps = state.PausedParticles[j];
                        if (ps != null) ps.Play(false);
                    }
                    state.PausedParticles.Clear();
                }
                state.IsParticlesPaused = wantParticles;
            }
            particlesPaused += state.PausedParticles.Count;

            var wantAnims = !isObjectiveOrStatic && (sqrDist > DistantAnimCullSqrDist || isBehind);
            if (wantAnims != state.IsAnimationsCulled)
            {
                if (wantAnims)
                {
                    state.DisabledAnimations.Clear();
                    for (var j = 0; j < state.Animations.Length; j++)
                    {
                        var anim = state.Animations[j];
                        if (anim != null && anim.enabled)
                        {
                            anim.enabled = false;
                            state.DisabledAnimations.Add(anim);
                        }
                    }
                }
                else
                {
                    for (var j = 0; j < state.DisabledAnimations.Count; j++)
                    {
                        var anim = state.DisabledAnimations[j];
                        if (anim != null) anim.enabled = true;
                    }
                    state.DisabledAnimations.Clear();
                }
                state.IsAnimationsCulled = wantAnims;
            }
            animsCulled += state.DisabledAnimations.Count;

            var wantLights = sqrDist > FarLightCullSqrDist || isBehind;
            if (wantLights != state.IsLightsCulled)
            {
                if (wantLights)
                {
                    state.DisabledLights.Clear();
                    for (var j = 0; j < state.NonDirectionalLights.Length; j++)
                    {
                        var l = state.NonDirectionalLights[j];
                        if (l != null && l.enabled)
                        {
                            l.enabled = false;
                            state.DisabledLights.Add(l);
                        }
                    }
                }
                else
                {
                    for (var j = 0; j < state.DisabledLights.Count; j++)
                    {
                        var l = state.DisabledLights[j];
                        if (l != null) l.enabled = true;
                    }
                    state.DisabledLights.Clear();
                }
                state.IsLightsCulled = wantLights;
            }
            lightsCulled += state.DisabledLights.Count;
        }

        _staleShipIds.Clear();
        foreach (var kvp in _shipCullStates)
        {
            if (kvp.Value.Ship == null || !kvp.Value.Ship.gameObject.activeInHierarchy)
            {
                _staleShipIds.Add(kvp.Key);
            }
        }
        for (var i = 0; i < _staleShipIds.Count; i++)
        {
            var staleId = _staleShipIds[i];
            if (_shipCullStates.TryGetValue(staleId, out var staleState))
            {
                RestoreShipCullState(staleState);
            }
            _shipCullStates.Remove(staleId);
        }

        if (lodsForced > PeakLodsForced) PeakLodsForced = lodsForced;
        if (detailsCulled > PeakDetailRenderersCulled) PeakDetailRenderersCulled = detailsCulled;
        if (particlesPaused > PeakParticlesPaused) PeakParticlesPaused = particlesPaused;
        if (animsCulled > PeakAnimationsCulled) PeakAnimationsCulled = animsCulled;
        if (lightsCulled > PeakShipLightsCulled) PeakShipLightsCulled = lightsCulled;
    }

    [HarmonyPatch(typeof(Ship), nameof(Ship.OnRemoteDestroy))]
    [HarmonyPatch(typeof(Ship), nameof(Ship.OnDisable))]
    [HarmonyPatch(typeof(Ship), nameof(Ship.OnDestroy))]
    [HarmonyPatch(typeof(Ship), nameof(Ship.RemoveGun))]
    [HarmonyPrefix]
    private static void Ship_BeforeLifecycleChange_Prefix(Ship __instance)
    {
        RestoreAndRemoveShipCullState(__instance);
    }

    [HarmonyPatch(typeof(Ship), nameof(Ship.AddGun))]
    [HarmonyPostfix]
    private static void Ship_AddGun_Postfix(Ship __instance)
    {
        RestoreAndRemoveShipCullState(__instance);
    }

    [HarmonyPatch(typeof(Turret), nameof(Turret.OnDisable))]
    [HarmonyPrefix]
    private static void Turret_OnDisable_Prefix(Turret __instance)
    {
        if (__instance != null && __instance.Ship != null)
        {
            RestoreAndRemoveShipCullState(__instance.Ship);
        }
    }

    [HarmonyPatch(typeof(Mission), nameof(Mission.OnDisable))]
    [HarmonyPatch(typeof(ShipRegistry), nameof(ShipRegistry.Clear))]
    [HarmonyPostfix]
    private static void OnMatchEndedOrCleared()
    {
        ClearCaches();
    }
}
