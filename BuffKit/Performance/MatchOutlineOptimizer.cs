using HarmonyLib;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace BuffKit.Performance;

/// <summary>
/// Reduces GPU and CPU overhead from OutlineHighlightingPost during matches:
/// uses half-resolution non-MSAA highlight/blur RenderTextures with compensated blur thickness,
/// skips rendering/compositing when no object is actively highlighted, and releases
/// workspaceBuffer in ReleaseBuffers to avoid VRAM leaks.
/// </summary>
[HarmonyPatch]
public static class MatchOutlineOptimizer
{
    private const float BufferResolutionScale = 0.5f;
    private const int MinBufferSize = 64;

    private static bool _enabled = true;
    private static int _toggleGeneration;
    private static bool _skipCompositeThisFrame;

    internal static bool Enabled => _enabled;

    internal static long OutlinePassesOptimized { get; private set; }
    internal static long EmptyOutlinePassesSkipped { get; private set; }

    private struct PreRenderBackup
    {
        public bool Modified;
        public float HighlightThickness;
    }

    private static readonly Dictionary<int, int> _bufferGenerations = new();

    private static void Prepare()
    {
        PerformanceSettings.EnsureRegistered();
    }

    internal static void RegisterSettings()
    {
        Settings.Settings.Instance.AddEntry("performance", "performance/optimize outline highlighting", OnEnabledChanged, _enabled);
    }

    private static void OnEnabledChanged(bool value)
    {
        _enabled = value;
        _toggleGeneration++;
        _skipCompositeThisFrame = false;
    }

    internal static void ResetCounters()
    {
        OutlinePassesOptimized = 0;
        EmptyOutlinePassesSkipped = 0;
    }

    internal static void ClearCaches()
    {
        _bufferGenerations.Clear();
        _skipCompositeThisFrame = false;
    }

    private static bool HasActiveHighlight()
    {
        var instance = OutlineHighlighting.Instance;
        if (instance == null || instance.Highlighted == null) return false;

        foreach (var kvp in instance.Highlighted)
        {
            if (kvp.Key != null && kvp.Value != null && kvp.Value.IsHighlighted)
            {
                return true;
            }
        }

        return false;
    }

    [HarmonyPatch(typeof(OutlineHighlightingPost), nameof(OutlineHighlightingPost.RefreshHighlightBuffer))]
    [HarmonyPrefix]
    private static bool OutlineHighlightingPost_RefreshHighlightBuffer_Prefix(OutlineHighlightingPost __instance)
    {
        if (__instance == null) return true;

        var id = __instance.GetInstanceID();
        if (!_enabled)
        {
            if (_bufferGenerations.TryGetValue(id, out var prevGen) && prevGen != _toggleGeneration)
            {
                __instance.ReleaseBuffers();
                _bufferGenerations[id] = _toggleGeneration;
            }
            return true;
        }

        var targetW = Mathf.Max(MinBufferSize, Mathf.FloorToInt(Screen.width * BufferResolutionScale));
        var targetH = Mathf.Max(MinBufferSize, Mathf.FloorToInt(Screen.height * BufferResolutionScale));
        var iterations = Mathf.Max(0, __instance.highlightIterations);

        if (__instance.highlightBuffer != null &&
            __instance.outputBuffer != null &&
            __instance.workspaceBuffer != null &&
            __instance.highlightBuffer.width == targetW &&
            __instance.highlightBuffer.height == targetH &&
            __instance.highlightBuffer.antiAliasing == 1 &&
            __instance.iterationBuffers != null &&
            __instance.iterationBuffers.Length == iterations &&
            _bufferGenerations.TryGetValue(id, out var gen) &&
            gen == _toggleGeneration)
        {
            return false;
        }

        __instance.ReleaseBuffers();

        __instance.highlightBuffer = new RenderTexture(targetW, targetH, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
        {
            antiAliasing = 1
        };
        __instance.outputBuffer = new RenderTexture(targetW, targetH, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
        {
            antiAliasing = 1
        };
        __instance.workspaceBuffer = new RenderTexture(targetW, targetH, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
        {
            antiAliasing = 1
        };

        __instance.iterationBuffers = new RenderTexture[iterations];
        for (var i = 0; i < iterations; i++)
        {
            __instance.iterationBuffers[i] = new RenderTexture(targetW, targetH, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default)
            {
                antiAliasing = 1
            };
        }

        _bufferGenerations[id] = _toggleGeneration;
        return false;
    }

    [HarmonyPatch(typeof(OutlineHighlightingPost), nameof(OutlineHighlightingPost.ReleaseBuffers))]
    [HarmonyPostfix]
    private static void OutlineHighlightingPost_ReleaseBuffers_Postfix(OutlineHighlightingPost __instance)
    {
        if (__instance == null || __instance.workspaceBuffer == null) return;

        __instance.workspaceBuffer.Release();
        UnityEngine.Object.Destroy(__instance.workspaceBuffer);
        __instance.workspaceBuffer = null;
    }

    [HarmonyPatch(typeof(OutlineHighlightingPost), nameof(OutlineHighlightingPost.OnPreRender))]
    [HarmonyPrefix]
    private static bool OutlineHighlightingPost_OnPreRender_Prefix(OutlineHighlightingPost __instance, out PreRenderBackup __state)
    {
        if (!_enabled || __instance == null)
        {
            _skipCompositeThisFrame = false;
            __state = default;
            return true;
        }

        if (!HasActiveHighlight())
        {
            _skipCompositeThisFrame = true;
            __state = default;
            EmptyOutlinePassesSkipped++;
            return false;
        }

        _skipCompositeThisFrame = false;
        __state = new PreRenderBackup
        {
            Modified = true,
            HighlightThickness = __instance.highlightThickness
        };

        __instance.highlightThickness = __state.HighlightThickness * BufferResolutionScale;
        OutlinePassesOptimized++;
        return true;
    }

    [HarmonyPatch(typeof(OutlineHighlightingPost), nameof(OutlineHighlightingPost.OnPreRender))]
    [HarmonyFinalizer]
    private static Exception OutlineHighlightingPost_OnPreRender_Finalizer(
        OutlineHighlightingPost __instance,
        Exception __exception,
        PreRenderBackup __state)
    {
        var backup = __state;
        if (backup.Modified && __instance != null)
        {
            __instance.highlightThickness = backup.HighlightThickness;
        }

        return __exception;
    }

    [HarmonyPatch(typeof(OutlineHighlightingPost), nameof(OutlineHighlightingPost.ApplyPostEffect), new[] { typeof(RenderTexture), typeof(RenderTexture) })]
    [HarmonyPrefix]
    private static bool OutlineHighlightingPost_ApplyPostEffect_Prefix(RenderTexture source, RenderTexture destination)
    {
        if (!_enabled || !_skipCompositeThisFrame) return true;

        Graphics.Blit(source, destination);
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
