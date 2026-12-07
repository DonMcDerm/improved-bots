using System;

namespace ImprovedBots.Core.LootCorpses;

public readonly record struct ClearancePoint(float X, float Y);

/// <summary>
/// Pure 2D segment-vs-AABB clearance helper for routing outside bots around the submarine hull
/// instead of letting Barotrauma's scooter steering drive straight into the roof or keel.
/// </summary>
public static class SubClearanceNavigator
{
    public const float DefaultClearanceMargin = 200f;

    public static bool SegmentIntersectsBounds(
        float x0,
        float y0,
        float x1,
        float y1,
        WorldBounds bounds)
    {
        float dx = x1 - x0;
        float dy = y1 - y0;

        float tMin = 0f;
        float tMax = 1f;

        if (!ClipAxis(dx, bounds.MinX - x0, bounds.MaxX - x0, ref tMin, ref tMax))
        {
            return false;
        }

        if (!ClipAxis(dy, bounds.MinY - y0, bounds.MaxY - y0, ref tMin, ref tMax))
        {
            return false;
        }

        return tMin <= tMax;
    }

    private static bool ClipAxis(float delta, float minOffset, float maxOffset, ref float tMin, ref float tMax)
    {
        if (MathF.Abs(delta) < 1e-6f)
        {
            return minOffset <= 0f && maxOffset >= 0f;
        }

        float inv = 1f / delta;
        float t1 = minOffset * inv;
        float t2 = maxOffset * inv;
        if (t1 > t2)
        {
            (t1, t2) = (t2, t1);
        }

        tMin = MathF.Max(tMin, t1);
        tMax = MathF.Min(tMax, t2);
        return tMin <= tMax;
    }

    public static ClearancePoint? GetClearanceWaypoint(
        float botX,
        float botY,
        float targetX,
        float targetY,
        WorldBounds subBounds,
        float margin = DefaultClearanceMargin)
    {
        if (!SegmentIntersectsBounds(botX, botY, targetX, targetY, subBounds))
        {
            return null;
        }

        float padMinX = subBounds.MinX - margin;
        float padMaxX = subBounds.MaxX + margin;
        float padMinY = subBounds.MinY - margin;
        float padMaxY = subBounds.MaxY + margin;
        float midY = (subBounds.MinY + subBounds.MaxY) * 0.5f;

        if (botX > padMinX && botX < padMaxX)
        {
            // Stage 1: inside a recessed notch / above keel or below roof — clear vertically first.
            if (botY > padMinY && botY < padMaxY)
            {
                float exitY = botY <= midY ? padMinY : padMaxY;
                return new ClearancePoint(botX, exitY);
            }

            // Stage 2: clear of keel/roof vertically — swim to nearest bow/stern corner at fixed Y.
            float leftCost = MathF.Abs(botX - padMinX) + MathF.Abs(targetX - padMinX);
            float rightCost = MathF.Abs(botX - padMaxX) + MathF.Abs(targetX - padMaxX);
            float cornerX = leftCost <= rightCost ? padMinX : padMaxX;
            float cornerY = botY <= midY ? padMinY : padMaxY;

            return new ClearancePoint(cornerX, cornerY);
        }

        // Stage 3: past bow/stern horizontally — move vertically past the roof/keel at fixed X.
        float edgeX = botX <= padMinX ? padMinX : padMaxX;
        float edgeY = targetY >= midY ? padMaxY : padMinY;

        return new ClearancePoint(edgeX, edgeY);
    }
}
