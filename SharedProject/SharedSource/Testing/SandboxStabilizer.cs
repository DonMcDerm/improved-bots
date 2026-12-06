#if DEBUG
using Barotrauma;

namespace ImprovedBots.Testing;

/// <summary>
/// Idempotent "make the main sub safe for AI scenarios" step.
/// </summary>
internal static class SandboxStabilizer
{
    /// <summary>Main thread only. Returns a short description of what was changed.</summary>
    public static string Stabilize()
    {
        var sub = Submarine.MainSub;
        if (sub == null) { return "no main sub"; }

        DebugBridge.TryExecuteConsoleCommand("enablecheats");
        sub.GodMode = true;

        foreach (var wall in Structure.WallList.ToList())
        {
            if (wall.Submarine != sub) { continue; }
            for (int i = 0; i < wall.SectionCount; i++)
            {
                wall.AddDamage(i, -100000.0f);
            }
        }

        foreach (var hull in Hull.HullList)
        {
            if (hull.Submarine == sub) { hull.WaterVolume = 0.0f; }
        }

        return $"stabilized '{sub.Info?.Name}' (godmode, walls repaired, hulls drained)";
    }
}
#endif
