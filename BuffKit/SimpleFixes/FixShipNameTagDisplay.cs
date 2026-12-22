using HarmonyLib;

namespace BuffKit.SimpleFixes;

/// <summary>
/// Fixes Alliance ship name tag and health bar overlay issues:
/// - Health bar missing background when a UIGenericHealthBar slot previously shown via
///   ActivateNameOnly() is reused for a health bar (healthGroup stays deactivated).
/// - Name tags and health bars getting stuck on screen during death/respawn because
///   UIOverlayManager.UpdateHighlightSpotting returns early without deactivating overlays
///   when NetworkedPlayer.Local.CurrentShip is null.
/// </summary>
[HarmonyPatch]
public static class FixShipNameTagDisplay
{
    private static void DeactivateOverlays(UIOverlayManager overlay)
    {
        if (overlay.radarBlips != null)
        {
            for (var i = 0; i < overlay.radarBlips.Length; i++)
            {
                var blip = overlay.radarBlips[i];
                if (blip != null)
                {
                    blip.DeactivateIfActivated(0f);
                }
            }
        }

        if (overlay.shipHealth != null)
        {
            for (var i = 0; i < overlay.shipHealth.Length; i++)
            {
                var health = overlay.shipHealth[i];
                if (health != null)
                {
                    health.Deactivate();
                }
            }
        }
    }

    [HarmonyPatch(typeof(UIOverlayManager), nameof(UIOverlayManager.UpdateHighlightSpotting))]
    [HarmonyPrefix]
    private static bool UpdateHighlightSpotting_Prefix(UIOverlayManager __instance)
    {
        if (__instance == null) return true;

        var local = NetworkedPlayer.Local;
        if (local == null)
        {
            DeactivateOverlays(__instance);
            return false;
        }

        if (!local.IsSpectator)
        {
            var localShip = local.CurrentShip;
            if (localShip == null || localShip.IsDead || local.WaitingForRespawn)
            {
                DeactivateOverlays(__instance);
                return false;
            }
        }

        return true;
    }

    [HarmonyPatch(typeof(UIGenericHealthBar), nameof(UIGenericHealthBar.DisplayDualBar))]
    [HarmonyPatch(typeof(UIGenericHealthBar), nameof(UIGenericHealthBar.DisplaySingleBar))]
    [HarmonyPrefix]
    private static void UIGenericHealthBar_DisplayBar_Prefix(UIGenericHealthBar __instance)
    {
        if (__instance != null &&
            __instance.root != null && __instance.root.Activated &&
            __instance.healthGroup != null && !__instance.healthGroup.Activated)
        {
            __instance.healthGroup.Activate(0f);
        }
    }
}
