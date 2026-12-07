using System;

namespace ImprovedBots.Core.LootCorpses;

/// <summary>
/// Pure configuration constants and AABB distance math for the Loot Corpses feature.
/// </summary>
public static class LootCorpsesConfig
{
    public const float DefaultRangeMeters = 100f;
    public const float MinRangeMeters = 10f;
    public const float MaxRangeMeters = 300f;
    public const float RangeStepMeters = 5f;
    public const float DisplayUnitsPerMeter = 100f;
    public const float ActiveTargetHysteresisMeters = 15f;
    public const float MinHealthAbortPercent = 40f;
    public const float MinOxygenAbortRatio = 0.25f;
    public const bool DefaultUseDivingScooter = true;
    public const float PreferredScooterBatteryPercent = 20f;

    public static float ClampRangeMeters(float meters)
    {
        if (float.IsNaN(meters) || float.IsInfinity(meters))
        {
            return DefaultRangeMeters;
        }

        return Math.Clamp(meters, MinRangeMeters, MaxRangeMeters);
    }

    public static float MetersToDisplayUnits(float meters) =>
        ClampRangeMeters(meters) * DisplayUnitsPerMeter;

    public static float DistanceSquaredToBounds(float x, float y, WorldBounds bounds)
    {
        float clampedX = Math.Clamp(x, bounds.MinX, bounds.MaxX);
        float clampedY = Math.Clamp(y, bounds.MinY, bounds.MaxY);
        float dx = x - clampedX;
        float dy = y - clampedY;
        return dx * dx + dy * dy;
    }

    public static bool IsWithinRange(float x, float y, WorldBounds bounds, float rangeDisplayUnits)
    {
        if (rangeDisplayUnits <= 0f) { return false; }
        return DistanceSquaredToBounds(x, y, bounds) <= rangeDisplayUnits * rangeDisplayUnits;
    }
}

/// <summary>
/// Axis-aligned bounding box in Barotrauma world display coordinates (Y-up).
/// </summary>
public readonly record struct WorldBounds(float MinX, float MinY, float MaxX, float MaxY);
