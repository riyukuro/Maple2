namespace Maple2.Model.Validators;

// A map's cube skills (the skill a cube such as a spike or lava block casts on whoever stands on it).
public static class CubeSkillRules {
    public const float MinIntervalSeconds = 0.1f;

    // CFieldData reads the map's cubeSkillIntervalTime in seconds and raises a value that is not 0 to at least 0.1
    // (commonfiles/fielddata.cpp:695-720). A map without one ticks at the global GlobalCubeSkillIntervalTime.
    public static TimeSpan Interval(float mapSeconds, TimeSpan global) {
        if (MathF.Abs(mapSeconds) < 1e-6f) {
            return global;
        }
        // Rounded to whole milliseconds: the field skill ticks in milliseconds, and 0.7f seconds is 699.99998 of them.
        return TimeSpan.FromMilliseconds(Math.Round(MathF.Max(mapSeconds, MinIntervalSeconds) * 1000d));
    }
}
