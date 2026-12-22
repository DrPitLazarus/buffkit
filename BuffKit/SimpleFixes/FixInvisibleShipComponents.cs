using HarmonyLib;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace BuffKit.SimpleFixes;

/// <summary>
/// Fixes the vanilla bug where ship components become invisible while remaining
/// collidable/interactable. OutlineHighlighting temporarily moves highlighted renderers to
/// highlightWorkLayer (30) during OnPreRender; overlapping HighlightData entries or an aborted
/// OnPreRender can overwrite originalLayers with layer 30 or skip ResetLayers, stranding
/// renderers on a layer the main camera does not render.
/// </summary>
[HarmonyPatch]
public static class FixInvisibleShipComponents
{
    private const int DefaultHighlightWorkLayer = 30;

    private static readonly Dictionary<int, int> _savedLayers = new();
    private static readonly List<GameObject> _movedThisPass = new(64);

    private static void RestoreAllMovedObjects()
    {
        for (var i = _movedThisPass.Count - 1; i >= 0; i--)
        {
            var go = _movedThisPass[i];
            if (go == null) continue;

            if (_savedLayers.TryGetValue(go.GetInstanceID(), out var savedLayer))
            {
                go.layer = savedLayer;
            }
        }

        _movedThisPass.Clear();
        _savedLayers.Clear();
    }

    [HarmonyPatch(typeof(OutlineHighlighting.HighlightData), nameof(OutlineHighlighting.HighlightData.SetRenderersToLayer), new[] { typeof(int) })]
    [HarmonyPrefix]
    private static bool HighlightData_SetRenderersToLayer_Prefix(OutlineHighlighting.HighlightData __instance, int layer)
    {
        if (__instance == null || __instance.visible == null) return false;

        var visible = __instance.visible;
        var orig = __instance.originalLayers;
        for (var i = 0; i < visible.Count; i++)
        {
            var r = visible[i];
            if (r == null) continue;

            var go = r.gameObject;
            if (go == null) continue;

            var id = go.GetInstanceID();
            var currentLayer = go.layer;
            if (!_savedLayers.TryGetValue(id, out var trueLayer))
            {
                if (currentLayer != layer)
                {
                    trueLayer = currentLayer;
                }
                else
                {
                    trueLayer = (orig != null && i < orig.Length && orig[i] != layer) ? orig[i] : 0;
                }

                _savedLayers[id] = trueLayer;
                _movedThisPass.Add(go);
            }

            if (orig != null && i < orig.Length)
            {
                orig[i] = trueLayer;
            }

            if (currentLayer != layer)
            {
                go.layer = layer;
            }
        }

        return false;
    }

    [HarmonyPatch(typeof(OutlineHighlighting.HighlightData), nameof(OutlineHighlighting.HighlightData.ResetLayers))]
    [HarmonyPrefix]
    private static bool HighlightData_ResetLayers_Prefix(OutlineHighlighting.HighlightData __instance)
    {
        if (__instance == null || __instance.visible == null) return false;

        var visible = __instance.visible;
        var orig = __instance.originalLayers;
        for (var i = 0; i < visible.Count; i++)
        {
            var r = visible[i];
            if (r == null) continue;

            var go = r.gameObject;
            if (go == null) continue;

            var id = go.GetInstanceID();
            if (_savedLayers.TryGetValue(id, out var savedLayer))
            {
                go.layer = savedLayer;
                _savedLayers.Remove(id);
            }
            else if (go.layer == DefaultHighlightWorkLayer)
            {
                go.layer = (orig != null && i < orig.Length && orig[i] != DefaultHighlightWorkLayer) ? orig[i] : 0;
            }
        }

        return false;
    }

    [HarmonyPatch(typeof(OutlineHighlightingPost), nameof(OutlineHighlightingPost.OnPreRender))]
    [HarmonyPatch(typeof(OutlineHighlightingSimple), nameof(OutlineHighlightingSimple.OnPostRender))]
    [HarmonyFinalizer]
    private static Exception OutlineHighlighting_RenderPass_Finalizer(Exception __exception)
    {
        RestoreAllMovedObjects();
        return __exception;
    }

    [HarmonyPatch(typeof(OutlineHighlightingPost), nameof(OutlineHighlightingPost.OnDisable))]
    [HarmonyPatch(typeof(OutlineHighlightingSimple), nameof(OutlineHighlightingSimple.OnDisable))]
    [HarmonyPatch(typeof(OutlineHighlighting), nameof(OutlineHighlighting.OnDisable))]
    [HarmonyPatch(typeof(Mission), nameof(Mission.OnDisable))]
    [HarmonyPostfix]
    private static void OnHighlightOrMissionDisabled()
    {
        RestoreAllMovedObjects();
    }
}
