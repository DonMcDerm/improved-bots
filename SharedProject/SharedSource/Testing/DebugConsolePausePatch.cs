#if DEBUG && CLIENT
using System.Reflection;
using HarmonyLib;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace ImprovedBots.Testing;

/// <summary>
/// Vanilla pauses singleplayer whenever the debug console is open, which freezes live DebugBridge
/// scenarios while the console is visible. Keep the game simulating so we can watch bots with the
/// console open; explicit pause (P / <c>pause</c> command / pause menu) still works.
/// </summary>
internal static class DebugConsolePausePatch
{
    private static Harmony? _harmony;
    private static AccessTools.FieldRef<GameMain, bool>? _pausedRef;
    private static PropertyInfo? _consoleIsOpen;
    private static FieldInfo? _consolePaused;

    public static void Apply()
    {
        if (_harmony != null) { return; }

        var consoleType = typeof(GameMain).Assembly.GetType("Barotrauma.DebugConsole");
        _consoleIsOpen = consoleType?.GetProperty("IsOpen", BindingFlags.Public | BindingFlags.Static);
        _consolePaused = consoleType?.GetField("Paused", BindingFlags.Public | BindingFlags.Static);
        _pausedRef = AccessTools.FieldRefAccess<GameMain, bool>("<Paused>k__BackingField");

        _harmony = new Harmony("ImprovedBots.Testing.DebugConsolePausePatch");
        var update = AccessTools.Method(typeof(GameMain), "Update", new[] { typeof(GameTime) });
        if (update != null)
        {
            _harmony.Patch(update, postfix: new HarmonyMethod(typeof(DebugConsolePausePatch), nameof(UpdatePostfix)));
        }

        Plugin.DebugConsole.NewMessage(
            "[ImprovedBots] Debug console will no longer pause singleplayer (DEBUG). Use P or the pause menu to pause.",
            Color.Cyan);
    }

    public static void Remove()
    {
        _harmony?.UnpatchSelf();
        _harmony = null;
        _pausedRef = null;
        _consoleIsOpen = null;
        _consolePaused = null;
    }

    private static void UpdatePostfix(GameMain __instance)
    {
        if (_pausedRef == null || __instance == null || _consoleIsOpen == null) { return; }
        if (_consoleIsOpen.GetValue(null) is not true) { return; }

        // Respect intentional pauses.
        if (_consolePaused?.GetValue(null) is true) { return; }
        if (GUI.PauseMenuOpen || GUI.SettingsMenuOpen) { return; }
        if (GameMain.NetworkMember != null) { return; }

        if (__instance.Paused)
        {
            _pausedRef(__instance) = false;
        }
    }
}
#endif
