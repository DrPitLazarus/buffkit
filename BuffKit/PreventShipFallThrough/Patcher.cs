using HarmonyLib;
using UnityEngine;

namespace BuffKit.PreventShipFallThrough
{
    [HarmonyPatch]
    internal static class Patcher
    {
        private const float MaxPhysicsDt = 0.05f;
        private const float MaxFallSpeed = -18f;
        private const float MaxDownwardStep = 0.5f;
        private const float MaxCounterRotationDownPush = 0.15f;
        private const float AntiTunnelCastRadius = 0.2f;
        private const float AntiTunnelCastStartHeight = 0.45f;

        private static bool _enabled = true;
        private static bool _firstPrepare = true;

        private static void Prepare()
        {
            if (!_firstPrepare) return;
            _firstPrepare = false;

            Settings.Settings.Instance.AddEntry("misc", "prevent falling through ship", v => _enabled = v, _enabled);
        }

        private static bool IsValidOnShip(LocalCharacterMotion motion, out Ship ship)
        {
            ship = null;
            if (!_enabled || motion == null || motion.InLobby || motion.UsingLadder || motion.CurrentPart != null ||
                motion.characterController == null || motion.transform == null)
            {
                return false;
            }

            var local = NetworkedPlayer.Local;
            if (local == null || local.IsSpectator || local.CurrentShip == null || local.CurrentShip.IsDead)
                return false;

            ship = local.CurrentShip;
            return motion.transform.parent == ship.cachedTransform;
        }

        [HarmonyPatch(typeof(LocalCharacterMotion), nameof(LocalCharacterMotion.UpdatePhysics))]
        [HarmonyPrefix]
        private static void UpdatePhysics_Prefix(ref float dt)
        {
            if (_enabled && dt > MaxPhysicsDt)
                dt = MaxPhysicsDt;
        }

        [HarmonyPatch(typeof(LocalCharacterMotion), nameof(LocalCharacterMotion.UpdatePhysics))]
        [HarmonyPostfix]
        private static void UpdatePhysics_Postfix(LocalCharacterMotion __instance)
        {
            if (_enabled && __instance != null && __instance.verticalVelocity < MaxFallSpeed)
                __instance.verticalVelocity = MaxFallSpeed;
        }

        [HarmonyPatch(typeof(LocalCharacterMotion), nameof(LocalCharacterMotion.CounterShipRotation))]
        [HarmonyPrefix]
        private static bool CounterShipRotation_Prefix(LocalCharacterMotion __instance, Vector3 worldEulerDelta)
        {
            if (!_enabled || __instance == null || __instance.characterController == null || __instance.transform == null)
                return true;

            var q = Quaternion.Euler(worldEulerDelta);
            var up = __instance.transform.up * __instance.characterController.height;
            var delta = (q * up) - up;
            if (__instance.characterController.isGrounded)
            {
                var groundPush = Mathf.Max(-MaxCounterRotationDownPush, -20f * Mathf.Min(Time.deltaTime, MaxPhysicsDt));
                delta.y += groundPush;
            }

            __instance.Move(delta);
            return false;
        }

        [HarmonyPatch(typeof(LocalCharacterMotion), nameof(LocalCharacterMotion.Move))]
        [HarmonyPrefix]
        private static void Move_Prefix(LocalCharacterMotion __instance, ref Vector3 delta)
        {
            if (!IsValidOnShip(__instance, out var ship))
                return;

            if (delta.y >= -0.001f)
                return;

            if (delta.y < -MaxDownwardStep)
                delta.y = -MaxDownwardStep;

            var pos = __instance.transform.position;
            var fallDist = -delta.y;
            var origin = pos + Vector3.up * AntiTunnelCastStartHeight;
            if (Physics.SphereCast(origin, AntiTunnelCastRadius, Vector3.down, out var hit,
                    AntiTunnelCastStartHeight + fallDist, LocalCharacterMotion.ShipMask, QueryTriggerInteraction.Ignore))
            {
                if (hit.collider != null &&
                    hit.transform.IsChildOf(ship.cachedTransform) &&
                    hit.normal.y > 0.35f &&
                    pos.y >= hit.point.y - 0.15f &&
                    pos.y + delta.y < hit.point.y)
                {
                    delta.y = Mathf.Max(delta.y, (hit.point.y - pos.y) - 0.02f);
                }
            }
        }
    }
}
