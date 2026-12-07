using System;
using ImprovedBots.Core.LootCorpses;
using Barotrauma;
using Barotrauma.Networking;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;

namespace ImprovedBots.LootCorpses;

/// <summary>
/// Registers and exposes the configurable corpse loot radius via Barotrauma's native Mod Settings menu.
/// </summary>
public static class LootCorpsesSettings
{
    public static readonly Identifier RangeSettingId = "improvedbots.lootcorpses.range".ToIdentifier();

    private static ISettingsService? _settingsService;
    private static FloatSetting? _rangeSetting;
    private static float? _testOverrideMeters;
    private static bool _initialized;

    public static float RangeMeters =>
        LootCorpsesConfig.ClampRangeMeters(_testOverrideMeters ?? _rangeSetting?.Value ?? LootCorpsesConfig.DefaultRangeMeters);

    public static float RangeDisplayUnits =>
        LootCorpsesConfig.MetersToDisplayUnits(RangeMeters);

    public static void Init()
    {
        if (_initialized) { return; }
        _initialized = true;

        _settingsService = PluginServiceProvider.GetService<ISettingsService>();
        if (_settingsService == null) { return; }

        var existing = _settingsService.RetrieveSetting<FloatSetting>(RangeSettingId);
        if (existing != null)
        {
            _rangeSetting = existing;
            return;
        }

        _rangeSetting = new FloatSetting(
            RangeSettingId,
            LootCorpsesConfig.DefaultRangeMeters,
            TextManager.Get("improvedbots.lootcorpses.settings.range"))
        {
            ShowInUI = true,
            ToolTip = TextManager.Get("improvedbots.lootcorpses.settings.range.tooltip"),
            Range = new Vector2(LootCorpsesConfig.MinRangeMeters, LootCorpsesConfig.MaxRangeMeters),
            StepValue = LootCorpsesConfig.RangeStepMeters,
            UseSlider = true,
            LabelFunc = static x => $"{MathF.Round(x)} m",
            SyncMode = SettingSyncMode.ServerAuthority,
            IsAllowedToSet = static (_, client) => client == null || client.Permissions.HasFlag(ClientPermissions.ManageRound)
        };

        _settingsService.RegisterSetting(_rangeSetting);
    }

    public static void SetRangeMetersForTesting(float? meters)
    {
        _testOverrideMeters = meters.HasValue ? LootCorpsesConfig.ClampRangeMeters(meters.Value) : null;
    }

    public static void Dispose()
    {
        _initialized = false;
        _testOverrideMeters = null;
        _rangeSetting = null;
        _settingsService = null;
    }
}
