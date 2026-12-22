using HarmonyLib;
using System.Collections.Generic;
using UnityEngine;

namespace BuffKit.Performance;

/// <summary>
/// Reduces CPU and GPU overhead from distant non-local crew avatars during matches:
/// throttles and distance/behind-camera culls AnimationLogic, CharacterAnimator, IKSolver,
/// and MeshSkinningBehaviour updates, and periodically culls distant PlayerRig renderers
/// and legacy Animation components.
/// </summary>
[HarmonyPatch]
public static class MatchAvatarOptimizer
{
    private const float AvatarThrottleSqrDist = 90f * 90f;
    private const float AvatarCullSqrDist = 180f * 180f;
    private const float AvatarBehindCullSqrDist = 60f * 60f;
    private const float IkThrottleSqrDist = 45f * 45f;
    private const float IkCullSqrDist = 80f * 80f;
    private const float IkBehindCullSqrDist = 35f * 35f;
    private const float RigCullSqrDist = 160f * 160f;
    private const float RigBehindCullSqrDist = 60f * 60f;
    private const float RigCullIntervalSeconds = 0.25f;

    private static bool _enabled = true;

    internal static bool Enabled => _enabled;

    internal static long AvatarAnimUpdatesSkipped { get; private set; }
    internal static long AvatarIkUpdatesSkipped { get; private set; }
    internal static long MeshSkinningSkipped { get; private set; }
    internal static int PeakAvatarsCulled { get; private set; }

    private sealed class RigCullState
    {
        public PlayerRig Rig;
        public bool IsCulled;
        public bool DisabledBody;
        public bool DisabledHat;
        public bool DisabledGoggles;
        public bool DisabledHair;
        public bool DisabledAnim;
        public Animation CachedAnim;
    }

    private static readonly Dictionary<int, AnimationLogic> _charAnimLogicCache = new();
    private static readonly Dictionary<int, RigCullState> _rigCullStates = new();
    private static readonly List<int> _staleRigIds = new();
    private static float _nextRigCullTime;

    private static void Prepare()
    {
        PerformanceSettings.EnsureRegistered();
    }

    internal static void RegisterSettings()
    {
        Settings.Settings.Instance.AddEntry("performance", "performance/optimize crew avatars", OnEnabledChanged, _enabled);
    }

    private static void OnEnabledChanged(bool value)
    {
        _enabled = value;
        if (!_enabled)
        {
            RestoreAllRigCullStates();
        }
    }

    internal static void ResetCounters()
    {
        AvatarAnimUpdatesSkipped = 0;
        AvatarIkUpdatesSkipped = 0;
        MeshSkinningSkipped = 0;
        PeakAvatarsCulled = 0;
    }

    internal static void ClearCaches()
    {
        RestoreAllRigCullStates();
        _rigCullStates.Clear();
        _charAnimLogicCache.Clear();
        _staleRigIds.Clear();
        _nextRigCullTime = 0f;
    }

    private static bool ShouldSkipAvatarUpdate(Component component, float throttleSqrDist, float cullSqrDist, float behindCullSqrDist)
    {
        if (!MatchAirshipOptimizer.TryGetCameraInfo(out var camPos, out var camForward))
        {
            return false;
        }

        var offset = component.transform.position - camPos;
        var sqrDist = offset.sqrMagnitude;
        if (sqrDist < throttleSqrDist)
        {
            return false;
        }

        var behindCam = Vector3.Dot(offset, camForward) < 0f;
        if (sqrDist > cullSqrDist || (behindCam && sqrDist > behindCullSqrDist))
        {
            return true;
        }

        return ((Time.frameCount + component.GetInstanceID()) & 1) != 0;
    }

    [HarmonyPatch(typeof(AnimationLogic), nameof(AnimationLogic.Update))]
    [HarmonyPatch(typeof(AnimationLogic), nameof(AnimationLogic.LateUpdate))]
    [HarmonyPrefix]
    private static bool AnimationLogic_UpdateOrLateUpdate_Prefix(AnimationLogic __instance)
    {
        if (!_enabled || __instance == null || __instance.IsLocalAvatar) return true;

        if (ShouldSkipAvatarUpdate(__instance, AvatarThrottleSqrDist, AvatarCullSqrDist, AvatarBehindCullSqrDist))
        {
            AvatarAnimUpdatesSkipped++;
            return false;
        }

        return true;
    }

    [HarmonyPatch(typeof(CharacterAnimator), nameof(CharacterAnimator.Update))]
    [HarmonyPrefix]
    private static bool CharacterAnimator_Update_Prefix(CharacterAnimator __instance)
    {
        if (!_enabled || __instance == null) return true;

        var id = __instance.GetInstanceID();
        if (!_charAnimLogicCache.TryGetValue(id, out var animLogic))
        {
            animLogic = __instance.GetComponent<AnimationLogic>();
            if (animLogic == null)
            {
                animLogic = __instance.GetComponentInParent<AnimationLogic>();
            }
            _charAnimLogicCache[id] = animLogic;
        }

        if (animLogic != null && animLogic.IsLocalAvatar) return true;

        if (ShouldSkipAvatarUpdate(__instance, AvatarThrottleSqrDist, AvatarCullSqrDist, AvatarBehindCullSqrDist))
        {
            AvatarAnimUpdatesSkipped++;
            return false;
        }

        return true;
    }

    [HarmonyPatch(typeof(IKSolver), nameof(IKSolver.LateUpdate))]
    [HarmonyPrefix]
    private static bool IKSolver_LateUpdate_Prefix(IKSolver __instance)
    {
        if (!_enabled || __instance == null) return true;

        if (ShouldSkipAvatarUpdate(__instance, IkThrottleSqrDist, IkCullSqrDist, IkBehindCullSqrDist))
        {
            AvatarIkUpdatesSkipped++;
            return false;
        }

        return true;
    }

    [HarmonyPatch(typeof(MeshSkinningBehaviour), nameof(MeshSkinningBehaviour.Update))]
    [HarmonyPrefix]
    private static bool MeshSkinningBehaviour_Update_Prefix(MeshSkinningBehaviour __instance)
    {
        if (!_enabled || __instance == null) return true;

        if (ShouldSkipAvatarUpdate(__instance, AvatarThrottleSqrDist, AvatarCullSqrDist, AvatarBehindCullSqrDist))
        {
            MeshSkinningSkipped++;
            return false;
        }

        return true;
    }

    [HarmonyPatch(typeof(PlayerRig), nameof(PlayerRig.Awake))]
    [HarmonyPatch(typeof(PlayerRig), nameof(PlayerRig.Initialize), new[] { typeof(bool) })]
    [HarmonyPostfix]
    private static void PlayerRig_Register_Postfix(PlayerRig __instance)
    {
        if (__instance == null) return;

        var id = __instance.GetInstanceID();
        if (!_rigCullStates.ContainsKey(id))
        {
            _rigCullStates[id] = new RigCullState { Rig = __instance };
        }
    }

    private static void RestoreRigCullState(RigCullState state)
    {
        if (!state.IsCulled) return;

        var rig = state.Rig;
        if (rig != null)
        {
            if (state.DisabledBody && rig.body != null) rig.body.enabled = true;
            if (state.DisabledHat && rig.hatRenderer != null) rig.hatRenderer.enabled = true;
            if (state.DisabledGoggles && rig.gogglesRenderer != null) rig.gogglesRenderer.enabled = true;
            if (state.DisabledHair && rig.hairRenderer != null) rig.hairRenderer.enabled = true;
            if (state.DisabledAnim && state.CachedAnim != null) state.CachedAnim.enabled = true;
        }

        state.IsCulled = false;
        state.DisabledBody = false;
        state.DisabledHat = false;
        state.DisabledGoggles = false;
        state.DisabledHair = false;
        state.DisabledAnim = false;
        state.CachedAnim = null;
    }

    private static void RestoreAllRigCullStates()
    {
        foreach (var kvp in _rigCullStates)
        {
            RestoreRigCullState(kvp.Value);
        }
    }

    [HarmonyPatch(typeof(Mission), nameof(Mission.Update))]
    [HarmonyPostfix]
    private static void Mission_Update_Postfix(Mission __instance)
    {
        if (!_enabled || __instance == null || !__instance.MatchInProgress) return;
        if (_rigCullStates.Count == 0) return;

        var now = Time.unscaledTime;
        if (now < _nextRigCullTime) return;
        _nextRigCullTime = now + RigCullIntervalSeconds;

        if (!MatchAirshipOptimizer.TryGetCameraInfo(out var camPos, out var camForward)) return;

        _staleRigIds.Clear();
        var culledCount = 0;

        foreach (var kvp in _rigCullStates)
        {
            var state = kvp.Value;
            var rig = state.Rig;
            if (rig == null)
            {
                _staleRigIds.Add(kvp.Key);
                continue;
            }

            if (rig.body != null && rig.body.updateWhenOffscreen)
            {
                rig.body.updateWhenOffscreen = false;
            }

            if (!rig.isThirdPerson || (rig.animationLogic != null && rig.animationLogic.IsLocalAvatar))
            {
                if (state.IsCulled)
                {
                    RestoreRigCullState(state);
                }
                continue;
            }

            var offset = rig.transform.position - camPos;
            var sqrDist = offset.sqrMagnitude;
            var behindCam = Vector3.Dot(offset, camForward) < 0f;
            var shouldCull = sqrDist > RigCullSqrDist || (behindCam && sqrDist > RigBehindCullSqrDist);

            if (shouldCull)
            {
                if (!state.IsCulled)
                {
                    if (rig.body != null && rig.body.enabled)
                    {
                        rig.body.enabled = false;
                        state.DisabledBody = true;
                    }
                    if (rig.hatRenderer != null && rig.hatRenderer.enabled)
                    {
                        rig.hatRenderer.enabled = false;
                        state.DisabledHat = true;
                    }
                    if (rig.gogglesRenderer != null && rig.gogglesRenderer.enabled)
                    {
                        rig.gogglesRenderer.enabled = false;
                        state.DisabledGoggles = true;
                    }
                    if (rig.hairRenderer != null && rig.hairRenderer.enabled)
                    {
                        rig.hairRenderer.enabled = false;
                        state.DisabledHair = true;
                    }

                    var anim = rig.animationLogic != null && rig.animationLogic.animator != null
                        ? rig.animationLogic.animator.animation
                        : null;
                    if (anim != null && anim.enabled)
                    {
                        anim.enabled = false;
                        state.CachedAnim = anim;
                        state.DisabledAnim = true;
                    }

                    state.IsCulled = true;
                }

                culledCount++;
            }
            else if (state.IsCulled)
            {
                RestoreRigCullState(state);
            }
        }

        for (var i = 0; i < _staleRigIds.Count; i++)
        {
            _rigCullStates.Remove(_staleRigIds[i]);
        }

        if (culledCount > PeakAvatarsCulled)
        {
            PeakAvatarsCulled = culledCount;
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
