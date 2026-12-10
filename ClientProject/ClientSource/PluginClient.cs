using ImprovedBots.Client.AutoBuild;
using ImprovedBots.Client.Commands;
using ImprovedBots.Client.Loadout;
using ImprovedBots.Client.Loot;
using ImprovedBots.Client.LootCorpses;
using ImprovedBots.Client.UI;
using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace ImprovedBots;

public partial class Plugin
{
    public static partial void InitProjectSpecific()
    {
        ExtendedCommandMenuPatch.Apply();
        CrewListBadgeManager.Apply();
        LoadoutAssignMenu.Register();
        AutoBuildMenu.Register();
        LootCorpsesMenu.Register();
        LootMenu.Register();
        LootCrewListBadge.Apply();
        LootContextMenuPatch.Apply();
        DebugConsole.NewMessage("[ImprovedBots] Client initialized.", Color.Cyan);
    }

    public static partial void DisposeProjectSpecific()
    {
        AutoBuildEditor.Close();
        LootContextMenuPatch.Remove();
        LootCrewListBadge.Remove();
        LootMenu.Unregister();
        AutoBuildMenu.Unregister();
        LootCorpsesMenu.Unregister();
        LoadoutEditor.Close();
        LoadoutAssignMenu.Unregister();
        CrewListBadgeManager.Remove();
        ExtendedCommandMenuPatch.Remove();
    }
}