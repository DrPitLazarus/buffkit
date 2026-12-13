using HarmonyLib;
using System;
using System.Text;
using UnityEngine;

namespace BuffKit.Performance;

/// <summary>
/// Optional running-match performance profiler that logs periodic snapshots and an end-of-match
/// summary (FPS, P95/worst frame time, peak airships, and optimization counters).
/// </summary>
[HarmonyPatch]
public static class MatchProfiler
{
    private const float PeriodicReportIntervalSeconds = 30f;
    private const int MaxSamples = 4096;

    private static bool _enabled = false;
    private static bool _matchActive;

    private static int _frameCount;
    private static double _totalTimeSeconds;
    private static float _worstFrameMs;
    private static float _periodicTimer;
    private static int _peakAirships;
    private static int _startGcGen0;
    private static long _startManagedBytes;

    private static readonly float[] _frameSamplesMs = new float[MaxSamples];
    private static readonly float[] _sortScratch = new float[MaxSamples];
    private static int _sampleWriteIndex;
    private static int _sampleCount;

    private static void Prepare()
    {
        PerformanceSettings.EnsureRegistered();
    }

    internal static void RegisterSettings()
    {
        Settings.Settings.Instance.AddEntry("performance", "performance/log match performance", v => _enabled = v, _enabled);
    }

    private static void ResetSession()
    {
        _frameCount = 0;
        _totalTimeSeconds = 0;
        _worstFrameMs = 0f;
        _periodicTimer = 0f;
        _peakAirships = 0;
        _sampleWriteIndex = 0;
        _sampleCount = 0;
        _startGcGen0 = GC.CollectionCount(0);
        _startManagedBytes = GC.GetTotalMemory(false);
        MatchAirshipOptimizer.ResetCounters();
        MatchAvatarOptimizer.ResetCounters();
        MatchExplosionOptimizer.ResetCounters();
        MatchCloudOptimizer.ResetCounters();
        MatchHudOptimizer.ResetCounters();
        MatchOutlineOptimizer.ResetCounters();
        MatchProjectileOptimizer.ResetCounters();
        MatchSceneOptimizer.ResetCounters();
        MatchWaterOptimizer.ResetCounters();
    }

    [HarmonyPatch(typeof(Mission), nameof(Mission.Awake))]
    [HarmonyPostfix]
    private static void Mission_Awake_Postfix()
    {
        ResetSession();
        _matchActive = true;
        if (_enabled)
        {
            MuseLog.Info("[MatchProfiler] Match session started.");
        }
    }

    [HarmonyPatch(typeof(Mission), nameof(Mission.Update))]
    [HarmonyPostfix]
    private static void Mission_Update_Postfix(Mission __instance)
    {
        if (!_enabled || !_matchActive || __instance == null || !__instance.MatchInProgress) return;

        var dt = Time.unscaledDeltaTime;
        if (dt <= 0f) return;

        var ms = dt * 1000f;
        _frameCount++;
        _totalTimeSeconds += dt;
        _periodicTimer += dt;
        if (ms > _worstFrameMs)
        {
            _worstFrameMs = ms;
        }

        _frameSamplesMs[_sampleWriteIndex] = ms;
        _sampleWriteIndex = (_sampleWriteIndex + 1) % MaxSamples;
        if (_sampleCount < MaxSamples)
        {
            _sampleCount++;
        }

        var airships = ShipRegistry.All != null ? ShipRegistry.All.Count : 0;
        if (airships > _peakAirships)
        {
            _peakAirships = airships;
        }

        if (_periodicTimer >= PeriodicReportIntervalSeconds)
        {
            _periodicTimer = 0f;
            LogSnapshot(airships);
        }
    }

    [HarmonyPatch(typeof(Mission), nameof(Mission.OnDisable))]
    [HarmonyPostfix]
    private static void Mission_OnDisable_Postfix()
    {
        if (!_matchActive) return;
        _matchActive = false;

        if (_enabled && _frameCount > 0)
        {
            LogSummary();
        }

        ResetSession();
    }

    private static float ComputePercentileMs(float percentile)
    {
        if (_sampleCount <= 0) return 0f;

        Array.Copy(_frameSamplesMs, _sortScratch, _sampleCount);
        Array.Sort(_sortScratch, 0, _sampleCount);

        var idx = Mathf.Clamp(Mathf.CeilToInt(_sampleCount * percentile) - 1, 0, _sampleCount - 1);
        return _sortScratch[idx];
    }

    private static void LogSnapshot(int currentAirships)
    {
        var avgFps = _totalTimeSeconds > 0 ? _frameCount / _totalTimeSeconds : 0;
        var p95Ms = ComputePercentileMs(0.95f);
        var gcGen0 = GC.CollectionCount(0) - _startGcGen0;

        MuseLog.Info(
            $"[MatchProfiler] fpsAvg={avgFps:F1}, p95={p95Ms:F1}ms, worst={_worstFrameMs:F1}ms | " +
            $"ships={currentAirships} (peak={_peakAirships}), gc0={gcGen0} | " +
            $"explosions={MatchExplosionOptimizer.ExplosionsAllowed}/{MatchExplosionOptimizer.TotalExplosionsRequested} " +
            $"(coalesced={MatchExplosionOptimizer.ExplosionsCoalesced}, capped={MatchExplosionOptimizer.ExplosionsCapped}, " +
            $"culled={MatchExplosionOptimizer.ExplosionsCulledOffscreen}, lightsSuppressed={MatchExplosionOptimizer.ExplosionLightsSuppressed}, " +
            $"active={MatchExplosionOptimizer.ActiveExplosionCount})");
    }

    private static void LogSummary()
    {
        var avgFps = _totalTimeSeconds > 0 ? _frameCount / _totalTimeSeconds : 0;
        var avgMs = _frameCount > 0 ? (_totalTimeSeconds * 1000.0) / _frameCount : 0;
        var p95Ms = ComputePercentileMs(0.95f);
        var gcGen0 = GC.CollectionCount(0) - _startGcGen0;
        var startMb = _startManagedBytes / (1024.0 * 1024.0);
        var endMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);

        var sb = new StringBuilder();
        sb.AppendLine("=== BuffKit Match Performance Summary ===");
        sb.AppendLine($"  Duration / Frames:              {_totalTimeSeconds:F1} s ({_frameCount} frames)");
        sb.AppendLine($"  FPS (avg) / Frame Time:         {avgFps:F1} fps (avg={avgMs:F2} ms, p95={p95Ms:F2} ms, worst={_worstFrameMs:F2} ms)");
        sb.AppendLine($"  Peak Active Airships:           {_peakAirships}");
        sb.AppendLine($"  GC Gen0 / Managed Heap:         {gcGen0} collections ({startMb:F1} MB -> {endMb:F1} MB)");
        sb.AppendLine($"  Airship Optimizer (enabled={MatchAirshipOptimizer.Enabled}):");
        sb.AppendLine($"    Overlay Allocs Avoided:       {MatchAirshipOptimizer.OverlayAllocsAvoided}");
        sb.AppendLine($"    Gun LateUpdate Cached:        {MatchAirshipOptimizer.GunLateUpdatesCached}");
        sb.AppendLine($"    Gun Glow Throttled:           {MatchAirshipOptimizer.GunGlowUpdatesThrottled}");
        sb.AppendLine($"    Light Culls Skipped:          {MatchAirshipOptimizer.LightCullsSkipped}");
        sb.AppendLine($"    Balloon Blends Throttled:     {MatchAirshipOptimizer.BalloonBlendsThrottled}");
        sb.AppendLine($"    SineFlag Updates Throttled:   {MatchAirshipOptimizer.FlagUpdatesThrottled}");
        sb.AppendLine($"    Armor Status Allocs Avoided:  {MatchAirshipOptimizer.ArmorStatusAllocsAvoided}");
        sb.AppendLine($"    NPC Status Allocs Avoided:    {MatchAirshipOptimizer.NpcStatusAllocsAvoided}");
        sb.AppendLine($"    Repair View Allocs Avoided:   {MatchAirshipOptimizer.RepairViewAllocsAvoided}");
        sb.AppendLine($"    Repairable LateUpdate Skip:   {MatchAirshipOptimizer.RepairableLateUpdatesSkipped}");
        sb.AppendLine($"    Decals Culled/Throttled:      {MatchAirshipOptimizer.DecalsCulled}");
        sb.AppendLine($"    Distant Culling Peak:         LOD={MatchAirshipOptimizer.PeakLodsForced}, mesh={MatchAirshipOptimizer.PeakDetailRenderersCulled}, ps={MatchAirshipOptimizer.PeakParticlesPaused}, anim={MatchAirshipOptimizer.PeakAnimationsCulled}, lt={MatchAirshipOptimizer.PeakShipLightsCulled}");
        sb.AppendLine($"  Explosion Optimizer (enabled={MatchExplosionOptimizer.Enabled}):");
        sb.AppendLine($"    Requested / Allowed:          {MatchExplosionOptimizer.TotalExplosionsRequested} / {MatchExplosionOptimizer.ExplosionsAllowed}");
        sb.AppendLine($"    Coalesced / Capped / Culled:  {MatchExplosionOptimizer.ExplosionsCoalesced} / {MatchExplosionOptimizer.ExplosionsCapped} / {MatchExplosionOptimizer.ExplosionsCulledOffscreen}");
        sb.AppendLine($"    Lights Suppressed:            {MatchExplosionOptimizer.ExplosionLightsSuppressed}");
        sb.AppendLine($"    Damping Updates Optimized:    {MatchExplosionOptimizer.DampingUpdatesOptimized}");
        sb.AppendLine($"    Peak Concurrent Explosions:   {MatchExplosionOptimizer.PeakActiveExplosions}");
        sb.AppendLine($"  Cloud Optimizer (enabled={MatchCloudOptimizer.Enabled}):");
        sb.AppendLine($"    Clouds Initialized Optimized: {MatchCloudOptimizer.CloudsInitializedOptimized}");
        sb.AppendLine($"    Cloud Fade Updates Skipped:   {MatchCloudOptimizer.CloudFadeUpdatesSkipped}");
        sb.AppendLine($"    Quad Cloud Rebuilds Skipped:  {MatchCloudOptimizer.QuadCloudRebuildsSkipped}");
        sb.AppendLine($"    Weather Cell Updates Skipped: {MatchCloudOptimizer.WeatherCellUpdatesThrottled}");
        sb.AppendLine($"  Water Optimizer (enabled={MatchWaterOptimizer.Enabled}):");
        sb.AppendLine($"    Reflection Passes Rendered:   {MatchWaterOptimizer.ReflectionPassesRendered}");
        sb.AppendLine($"    Reflection Passes Skipped:    {MatchWaterOptimizer.ReflectionPassesSkipped}");
        sb.AppendLine($"    Reflection Shadows Avoided:   {MatchWaterOptimizer.ShadowPassesAvoided}");
        sb.AppendLine($"    Water Shader Updates Skipped: {MatchWaterOptimizer.WaterShaderUpdatesSkipped}");
        sb.AppendLine($"  HUD Optimizer (enabled={MatchHudOptimizer.Enabled}):");
        sb.AppendLine($"    Screen Markers Optimized:     {MatchHudOptimizer.ScreenMarkerUpdatesOptimized}");
        sb.AppendLine($"    Compass Updates Throttled:    {MatchHudOptimizer.CompassUpdatesThrottled}");
        sb.AppendLine($"    Sibling Reorders Skipped:     {MatchHudOptimizer.SiblingReordersSkipped}");
        sb.AppendLine($"    Map Grid Redraws Skipped:     {MatchHudOptimizer.MapGridRedrawsSkipped}");
        sb.AppendLine($"    Latency Updates Skipped:      {MatchHudOptimizer.LatencyUpdatesSkipped}");
        sb.AppendLine($"  Avatar Optimizer (enabled={MatchAvatarOptimizer.Enabled}):");
        sb.AppendLine($"    Avatar Anim Updates Skipped:  {MatchAvatarOptimizer.AvatarAnimUpdatesSkipped}");
        sb.AppendLine($"    Avatar IK Updates Skipped:    {MatchAvatarOptimizer.AvatarIkUpdatesSkipped}");
        sb.AppendLine($"    Mesh Skinning Skipped:        {MatchAvatarOptimizer.MeshSkinningSkipped}");
        sb.AppendLine($"    Peak Avatars Culled:          {MatchAvatarOptimizer.PeakAvatarsCulled}");
        sb.AppendLine($"  Outline Optimizer (enabled={MatchOutlineOptimizer.Enabled}):");
        sb.AppendLine($"    Outline Passes Optimized:     {MatchOutlineOptimizer.OutlinePassesOptimized}");
        sb.AppendLine($"    Empty Outline Passes Skipped: {MatchOutlineOptimizer.EmptyOutlinePassesSkipped}");
        sb.AppendLine($"  Projectile Optimizer (enabled={MatchProjectileOptimizer.Enabled}):");
        sb.AppendLine($"    Camera.main Lookups Cached:   {MatchProjectileOptimizer.CameraMainLookupsCached}");
        sb.AppendLine($"    Idle Trail Updates Skipped:   {MatchProjectileOptimizer.IdleTrailUpdatesSkipped}");
        sb.AppendLine($"    Trail Rebuilds Throttled:     {MatchProjectileOptimizer.TrailRebuildsThrottled}");
        sb.AppendLine($"    Flare Quads Culled:           {MatchProjectileOptimizer.FlareQuadsCulled}");
        sb.AppendLine($"    Flare Raycasts Throttled:     {MatchProjectileOptimizer.FlareRaycastsThrottled}");
        sb.AppendLine($"  Scene Optimizer (enabled={MatchSceneOptimizer.Enabled}):");
        sb.AppendLine($"    OverlapSphere Allocs Avoided: {MatchSceneOptimizer.OverlapSphereAllocsAvoided}");
        sb.AppendLine($"    Distant Turret Updates Skip:  {MatchSceneOptimizer.DistantTurretUpdatesSkipped}");
        sb.AppendLine($"    Camera Layer Culls Applied:   {MatchSceneOptimizer.CameraLayerCullsApplied}");
        sb.AppendLine($"    Cubemap Lighting Skipped:     {MatchSceneOptimizer.CubemapLightingUpdatesSkipped}");
        sb.Append($"    Offscreen Particle Allocs:    {MatchSceneOptimizer.OffscreenParticleAllocsAvoided}");

        MuseLog.Info(sb.ToString());
    }
}
