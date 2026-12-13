namespace BuffKit.Performance;

/// <summary>
/// Registers all Performance settings in a deterministic order so optimization toggles
/// stay grouped together above logging toggles regardless of Harmony patch discovery order.
/// </summary>
internal static class PerformanceSettings
{
    private static bool _registered;

    internal static void EnsureRegistered()
    {
        if (_registered) return;
        _registered = true;

        FasterStartup.RegisterSettings();
        MatchAirshipOptimizer.RegisterSettings();
        MatchAvatarOptimizer.RegisterSettings();
        MatchCloudOptimizer.RegisterSettings();
        MatchExplosionOptimizer.RegisterSettings();
        MatchHudOptimizer.RegisterSettings();
        MatchOutlineOptimizer.RegisterSettings();
        MatchProjectileOptimizer.RegisterSettings();
        MatchSceneOptimizer.RegisterSettings();
        MatchWaterOptimizer.RegisterSettings();
        MatchProfiler.RegisterSettings();
        StartupProfiler.RegisterSettings();
    }
}
