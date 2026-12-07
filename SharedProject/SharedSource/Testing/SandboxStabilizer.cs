#if DEBUG
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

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
        Submarine.LockX = true;
        Submarine.LockY = true;
        sub.Velocity = Vector2.Zero;
        sub.EnableMaintainPosition();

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

        foreach (var item in Item.ItemList)
        {
            if (item.Removed || item.Submarine != sub) { continue; }
            if (item.GetComponent<Reactor>() is not { } reactor) { continue; }

            item.Condition = item.MaxCondition;
            if (item.OwnInventory != null)
            {
                foreach (var fuel in item.OwnInventory.AllItems)
                {
                    if (fuel != null && !fuel.Removed)
                    {
                        fuel.Condition = fuel.MaxCondition;
                    }
                }
            }

            reactor.PowerOn = true;
            reactor.AutoTemp = true;
        }

        return $"stabilized '{sub.Info?.Name}' (godmode, position locked, walls repaired, hulls drained, reactor on auto)";
    }
}
#endif
