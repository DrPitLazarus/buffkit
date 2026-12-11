using HarmonyLib;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace BuffKit.Performance;

/// <summary>
/// Prevents frame-time spikes from heavy projectile explosions during matches by:
/// hoisting constant Mathf.Pow out of ParticleEffect's per-particle damping loop,
/// coalescing overlapping same-frame/tight-window explosions, culling distant/offscreen explosions
/// under load, capping simultaneous active explosion systems and point lights, and reducing
/// explosion particle emission under heavy load using the game's built-in quality levels.
/// </summary>
[HarmonyPatch]
public static class MatchExplosionOptimizer
{
    private const float CoalesceWindowSeconds = 0.075f;
    private const float CoalesceSamePrefabSqrDist = 5.5f * 5.5f;
    private const float CoalesceAnySqrDist = 3.2f * 3.2f;
    private const float CloseCameraProtectionSqrDist = 25f * 25f;
    private const float MaxExplosionDistanceSqr = 550f * 550f;
    private const int OffscreenCullMinActive = 6;
    private const float OffscreenCullMinSqrDist = 40f * 40f;
    private const int MaxActiveExplosions = 16;
    private const int MaxActiveExplosionsLocalOverflow = 20;
    private const int MaxActiveExplosionLights = 2;
    private const float MaxExplosionLightSqrDist = 120f * 120f;
    private const int HeavyLoadParticleThreshold = 6;
    private const float MaxTrackedExplosionAgeSeconds = 6.0f;
    private const int RecentRingSize = 32;

    private static bool _enabled = true;
    private static bool _firstPrepare = true;

    internal static bool Enabled => _enabled;

    internal static long TotalExplosionsRequested { get; private set; }
    internal static long ExplosionsAllowed { get; private set; }
    internal static long ExplosionsCoalesced { get; private set; }
    internal static long ExplosionsCapped { get; private set; }
    internal static long ExplosionsCulledOffscreen { get; private set; }
    internal static long ExplosionLightsSuppressed { get; private set; }
    internal static long DampingUpdatesOptimized { get; private set; }
    internal static int PeakActiveExplosions { get; private set; }
    internal static int ActiveExplosionCount => _activeExplosions.Count;

    private struct RecentExplosion
    {
        public float Time;
        public int PrefabId;
        public Vector3 Position;
    }

    private struct ActiveExplosion
    {
        public OneShotEffectSystem System;
        public float SpawnTime;
        public Vector3 Position;
        public bool IsLocalShip;
    }

    private static readonly RecentExplosion[] _recentRing = new RecentExplosion[RecentRingSize];
    private static int _recentRingIndex;
    private static readonly List<ActiveExplosion> _activeExplosions = new(MaxActiveExplosionsLocalOverflow + 2);
    private static readonly List<LightEffect> _activeExplosionLights = new(8);
    private static readonly HashSet<int> _suppressedLights = new();

    private static void Prepare()
    {
        if (!_firstPrepare) return;
        _firstPrepare = false;

        Settings.Settings.Instance.AddEntry("performance", "performance/optimize explosion effects", v => _enabled = v, _enabled);
    }

    internal static void ResetCounters()
    {
        TotalExplosionsRequested = 0;
        ExplosionsAllowed = 0;
        ExplosionsCoalesced = 0;
        ExplosionsCapped = 0;
        ExplosionsCulledOffscreen = 0;
        ExplosionLightsSuppressed = 0;
        DampingUpdatesOptimized = 0;
        PeakActiveExplosions = 0;
    }

    internal static void ClearState()
    {
        Array.Clear(_recentRing, 0, _recentRing.Length);
        _recentRingIndex = 0;
        _activeExplosions.Clear();
        _activeExplosionLights.Clear();
        _suppressedLights.Clear();
    }

    [HarmonyPatch(typeof(ParticleEffect), nameof(ParticleEffect.Update))]
    [HarmonyPrefix]
    private static bool ParticleEffect_Update_Prefix(ParticleEffect __instance)
    {
        if (!_enabled || __instance == null) return true;

        // Only replace the expensive damped-particle Update path; let other systems run untouched.
        if (__instance.IsComplete || !__instance.playing || __instance.hasPlayedOnce || __instance.legacy || __instance.damping == 0f)
        {
            return true;
        }

        var ps = __instance.particleSystem;
        if (ps == null) return true;

        var count = ps.particleCount;
        if (count > 0)
        {
            if (__instance.particles == null || __instance.particles.Length < count)
            {
                __instance.particles = new ParticleSystem.Particle[count];
            }

            ps.GetParticles(__instance.particles);
            var dampFactor = Mathf.Pow(1f - __instance.damping, Time.deltaTime);
            for (var i = 0; i < count; i++)
            {
                __instance.particles[i].velocity *= dampFactor;
            }
            ps.SetParticles(__instance.particles, count);
        }

        __instance.activeTimer += Time.deltaTime;
        if (__instance.pauseWhenOffscreen && !__instance.IsEffectActive && !__instance.isVisible)
        {
            __instance.ResumeFromPause();
        }

        var activeInHierarchy = ps.gameObject.activeInHierarchy;
        if (activeInHierarchy && !__instance.IsSystemAlive(true))
        {
            __instance.ReturnEffect();
            DampingUpdatesOptimized++;
            return false;
        }

        if (activeInHierarchy && ps.particleCount == 0 && !__instance.emissionControl.enabled && ps.main.loop)
        {
            __instance.ReturnEffect();
        }

        DampingUpdatesOptimized++;
        return false;
    }

    [HarmonyPatch(typeof(AmmoEffectControls), nameof(AmmoEffectControls.PlayOnHit), new[] { typeof(OneShotEffectSystem), typeof(Transform), typeof(Vector3), typeof(Quaternion), typeof(bool) })]
    [HarmonyPrefix]
    private static bool AmmoEffectControls_PlayOnHit_Prefix(
        AmmoEffectControls __instance,
        OneShotEffectSystem effectSystem,
        Transform parent,
        Vector3 position,
        Quaternion rotation,
        bool armed)
    {
        if (!_enabled || __instance == null || effectSystem == null) return true;
        if (Mission.Instance == null || !Mission.Instance.MatchInProgress) return true;

        TotalExplosionsRequested++;
        var now = Time.time;
        PruneActiveExplosions(now);

        var hasCam = MatchAirshipOptimizer.TryGetCameraInfo(out var camPos, out var camForward);
        var sqrDist = hasCam ? (position - camPos).sqrMagnitude : 0f;

        if (ShouldSkipExplosion(effectSystem.GetInstanceID(), position, hasCam, camPos, camForward, sqrDist, __instance.IsOnLocalShip, now))
        {
            FinalizeSkippedAmmo(__instance);
            return false;
        }

        var cap = (__instance.IsOnLocalShip || (hasCam && sqrDist < CloseCameraProtectionSqrDist))
            ? MaxActiveExplosionsLocalOverflow
            : MaxActiveExplosions;
        if (_activeExplosions.Count >= cap)
        {
            ExplosionsCapped++;
            FinalizeSkippedAmmo(__instance);
            return false;
        }

        RecordRecentExplosion(effectSystem.GetInstanceID(), position, now);
        ExplosionsAllowed++;

        var instance = __instance.PoolEffect(effectSystem, false) as OneShotEffectSystem;
        if (instance == null)
        {
            MuseLog.Warn("Either onHitEffect is missing or it is not set as a OneShotEffectSystem", null);
            FinalizeSkippedAmmo(__instance);
            return false;
        }

        __instance.SetupOnHitValues(instance);
        var instanceTransform = instance.transform;
        instanceTransform.position = position;
        TransformExtensions.SetEffectParent(instanceTransform, parent);

        TrackExplosionStart(instance, now, position, __instance.IsOnLocalShip, hasCam, sqrDist);
        var heavyLoad = _activeExplosions.Count >= HeavyLoadParticleThreshold;

        instance.StartAll(default(KeyValuePair<EffectParameterOptions, float>));

        if (heavyLoad)
        {
            ApplyReducedParticleEmission(instance);
        }

        FinalizeSkippedAmmo(__instance);
        return false;
    }

    [HarmonyPatch(typeof(ArmedAmmoEffectControls), nameof(ArmedAmmoEffectControls.PlayNotArmedHit), new[] { typeof(Transform), typeof(Vector3), typeof(Quaternion) })]
    [HarmonyPrefix]
    private static bool ArmedAmmoEffectControls_PlayNotArmedHit_Prefix(ArmedAmmoEffectControls __instance, Vector3 position)
    {
        if (!_enabled || __instance == null) return true;
        if (Mission.Instance == null || !Mission.Instance.MatchInProgress) return true;

        var prefab = __instance.ammoEffect != null ? __instance.ammoEffect.onNotArmedHitEffect : null;
        if (prefab == null) return true;

        TotalExplosionsRequested++;
        var now = Time.time;
        PruneActiveExplosions(now);

        var hasCam = MatchAirshipOptimizer.TryGetCameraInfo(out var camPos, out var camForward);
        var sqrDist = hasCam ? (position - camPos).sqrMagnitude : 0f;

        if (ShouldSkipExplosion(prefab.GetInstanceID(), position, hasCam, camPos, camForward, sqrDist, __instance.IsOnLocalShip, now))
        {
            return false;
        }

        RecordRecentExplosion(prefab.GetInstanceID(), position, now);
        ExplosionsAllowed++;
        return true;
    }

    [HarmonyPatch(typeof(OneShotEffectSystem), nameof(OneShotEffectSystem.ReturnEffectSystemToPool))]
    [HarmonyPrefix]
    private static void OneShotEffectSystem_ReturnEffectSystemToPool_Prefix(OneShotEffectSystem __instance)
    {
        if (__instance == null) return;

        for (var i = _activeExplosions.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_activeExplosions[i].System, __instance))
            {
                _activeExplosions.RemoveAt(i);
            }
        }

        RemoveLightsForSystem(__instance);
    }

    [HarmonyPatch(typeof(LightEffect), nameof(LightEffect.StartEffect), new[] { typeof(KeyValuePair<EffectParameterOptions, float>) })]
    [HarmonyPrefix]
    private static bool LightEffect_StartEffect_Prefix(LightEffect __instance)
    {
        if (__instance == null) return true;
        if (!_suppressedLights.Remove(__instance.GetInstanceID())) return true;

        if (__instance.light != null)
        {
            __instance.light.enabled = false;
        }

        // CompleteEffect notifies OneShotEffectSystem.OnEffectComplete so pooled effects still return cleanly.
        __instance.CompleteEffect();
        return false;
    }

    [HarmonyPatch(typeof(Mission), nameof(Mission.OnDisable))]
    [HarmonyPatch(typeof(ShipRegistry), nameof(ShipRegistry.Clear))]
    [HarmonyPostfix]
    private static void OnMatchEndedOrCleared()
    {
        ClearState();
    }

    private static bool ShouldSkipExplosion(
        int prefabId,
        Vector3 position,
        bool hasCam,
        Vector3 camPos,
        Vector3 camForward,
        float sqrDist,
        bool isOnLocalShip,
        float now)
    {
        if (hasCam && sqrDist > MaxExplosionDistanceSqr)
        {
            ExplosionsCulledOffscreen++;
            return true;
        }

        if (hasCam && !isOnLocalShip && _activeExplosions.Count >= OffscreenCullMinActive && sqrDist > OffscreenCullMinSqrDist)
        {
            if (Vector3.Dot(camForward, position - camPos) < -5f)
            {
                ExplosionsCulledOffscreen++;
                return true;
            }
        }

        var matchCount = 0;
        for (var i = 0; i < _recentRing.Length; i++)
        {
            var entry = _recentRing[i];
            if (entry.Time <= 0f || now - entry.Time > CoalesceWindowSeconds) continue;

            var deltaSqr = (position - entry.Position).sqrMagnitude;
            if ((entry.PrefabId == prefabId && deltaSqr <= CoalesceSamePrefabSqrDist) || deltaSqr <= CoalesceAnySqrDist)
            {
                matchCount++;
            }
        }

        var allowedOverlap = sqrDist < CloseCameraProtectionSqrDist ? 2 : 1;
        if (matchCount >= allowedOverlap)
        {
            ExplosionsCoalesced++;
            return true;
        }

        return false;
    }

    private static void FinalizeSkippedAmmo(AmmoEffectControls ammo)
    {
        ammo.hasExploded = true;
        if (ammo.flyByAudio != null)
        {
            ammo.flyByAudio.EndEffect();
        }
    }

    private static void RecordRecentExplosion(int prefabId, Vector3 position, float now)
    {
        _recentRing[_recentRingIndex] = new RecentExplosion
        {
            Time = now,
            PrefabId = prefabId,
            Position = position
        };
        _recentRingIndex = (_recentRingIndex + 1) % _recentRing.Length;
    }

    private static void PruneActiveExplosions(float now)
    {
        for (var i = _activeExplosions.Count - 1; i >= 0; i--)
        {
            var entry = _activeExplosions[i];
            var sys = entry.System;
            if (sys == null || !sys.gameObject.activeInHierarchy || sys.isReturned || now - entry.SpawnTime > MaxTrackedExplosionAgeSeconds)
            {
                if (sys != null) RemoveLightsForSystem(sys);
                _activeExplosions.RemoveAt(i);
            }
        }

        for (var i = _activeExplosionLights.Count - 1; i >= 0; i--)
        {
            var le = _activeExplosionLights[i];
            if (le == null || !le.gameObject.activeInHierarchy || le.IsComplete)
            {
                _activeExplosionLights.RemoveAt(i);
            }
        }
    }

    private static void TrackExplosionStart(
        OneShotEffectSystem instance,
        float now,
        Vector3 position,
        bool isLocalShip,
        bool hasCam,
        float sqrDist)
    {
        _activeExplosions.Add(new ActiveExplosion
        {
            System = instance,
            SpawnTime = now,
            Position = position,
            IsLocalShip = isLocalShip
        });

        if (_activeExplosions.Count > PeakActiveExplosions)
        {
            PeakActiveExplosions = _activeExplosions.Count;
        }

        var effects = instance.effects;
        if (effects == null) return;

        for (var i = 0; i < effects.Count; i++)
        {
            if (effects[i] is LightEffect le)
            {
                if (_activeExplosionLights.Count >= MaxActiveExplosionLights || (hasCam && sqrDist > MaxExplosionLightSqrDist))
                {
                    _suppressedLights.Add(le.GetInstanceID());
                    ExplosionLightsSuppressed++;
                }
                else
                {
                    _activeExplosionLights.Add(le);
                }
            }
        }
    }

    private static void RemoveLightsForSystem(OneShotEffectSystem sys)
    {
        var effects = sys.effects;
        if (effects == null) return;

        for (var i = 0; i < effects.Count; i++)
        {
            if (effects[i] is LightEffect le)
            {
                _suppressedLights.Remove(le.GetInstanceID());
                _activeExplosionLights.Remove(le);
            }
        }
    }

    private static void ApplyReducedParticleEmission(OneShotEffectSystem instance)
    {
        var effects = instance.effects;
        if (effects == null) return;

        for (var i = 0; i < effects.Count; i++)
        {
            if (effects[i] is ParticleEffect pe && pe.childQuality != null)
            {
                var qualities = pe.childQuality;
                for (var q = 0; q < qualities.Length; q++)
                {
                    var quality = qualities[q];
                    if (quality != null)
                    {
                        quality.SetReducedEmissionQuality();
                    }
                }
            }
        }
    }
}
