using ImprovedBots.Client.AutoBuild;
using ImprovedBots.Client.Commands;
using ImprovedBots.Client.Loadout;
using ImprovedBots.Client.LootCorpses;
using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace ImprovedBots;

public partial class Plugin
{
    public static partial void InitProjectSpecific()
    {
        ExtendedCommandMenuPatch.Apply();
        LoadoutAssignMenu.Register();
        AutoBuildMenu.Register();
        LootCorpsesMenu.Register();
        DebugConsole.NewMessage("[ImprovedBots] Client initialized.", Color.Cyan);
    }

    public static partial void DisposeProjectSpecific()
    {
        AutoBuildEditor.Close();
        AutoBuildMenu.Unregister();
        LootCorpsesMenu.Unregister();
        LoadoutEditor.Close();
        LoadoutAssignMenu.Unregister();
        ExtendedCommandMenuPatch.Remove();
    }
}