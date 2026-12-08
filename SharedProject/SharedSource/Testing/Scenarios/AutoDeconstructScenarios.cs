#if DEBUG
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using ImprovedBots.AutoDeconstruct;
using ImprovedBots.Scheduling;

namespace ImprovedBots.Testing.Scenarios;

/// <summary>
/// Live in-game integration tests for the Auto Deconstruct feature.
/// </summary>
internal static class AutoDeconstructScenarios
{
    private const string DeconstructorSub = "Humpback";

    public static void Register()
    {
        GameTestRegistry.Register(new GameTest
        {
            Name = "autodeconstruct.empty_ammo_box",
            Description = "When enabled, empty ammo boxes are auto-marked for deconstruction (for vanilla cleanup/deconstruct bots) while full ammo boxes remain unmarked.",
            TimeoutSeconds = 45f,
            RequiredSub = DeconstructorSub,
            Run = DeconstructEmptyAmmoBox
        });

        GameTestRegistry.Register(new GameTest
        {
            Name = "autodeconstruct.delivery_crate",
            Description = "When enabled, empty delivery crates are auto-marked for deconstruction (for vanilla cleanup/deconstruct bots) while non-empty and cargo mission crates remain unmarked.",
            TimeoutSeconds = 45f,
            RequiredSub = DeconstructorSub,
            Run = DeconstructDeliveryCrate
        });
    }

    private static IEnumerable<GameTestWait?> DeconstructEmptyAmmoBox(GameTestContext ctx)
    {
        ctx.RequireRunningRound();
        var sub = Submarine.MainSub!;
        var decon = FindDeconstructor(ctx, sub);
        var spawnHull = decon.Item.CurrentHull ?? Hull.HullList.FirstOrDefault(h => h.Submarine == sub);
        ctx.Assert(spawnHull != null, "No hull found near deconstructor.");

        var getBot = ctx.SpawnCrewBot("AutoDeconAmmoBot", spawnHull!.WorldPosition);
        yield return GameTestWait.Until(() => getBot() != null, 10f, "spawn crew bot");

        var emptyBoxRef = ctx.SpawnItem("coilgunammobox", spawnHull.WorldPosition);
        var fullBoxRef = ctx.SpawnItem("coilgunammobox", spawnHull.WorldPosition);
        yield return GameTestWait.Until(() => emptyBoxRef.IsSpawned && fullBoxRef.IsSpawned, 10f, "spawn ammo boxes");

        var emptyBox = emptyBoxRef.Value!;
        var fullBox = fullBoxRef.Value!;
        emptyBox.Condition = 0f;
        fullBox.Condition = fullBox.MaxCondition;

        AutoDeconstructSettings.SetDeconstructEmptyAmmoBoxesForTesting(true);
        AutoDeconstructSettings.SetDeconstructDeliveryCratesForTesting(false);
        ctx.OnCleanup(() =>
        {
            AutoDeconstructSettings.SetDeconstructEmptyAmmoBoxesForTesting(null);
            AutoDeconstructSettings.SetDeconstructDeliveryCratesForTesting(null);
        });

        ItemIndex.Rebuild();

        yield return GameTestWait.Until(
            () => Item.DeconstructItems.Contains(emptyBox),
            10f,
            "empty ammo box auto-marked for deconstruction");

        ctx.Assert(!Item.DeconstructItems.Contains(fullBox), "Full ammo box must not be marked for deconstruction.");

        var bot = getBot()!;
        var deconOrderPrefab = OrderPrefab.Prefabs["deconstructitems".ToIdentifier()];
        ctx.Assert(deconOrderPrefab != null, "deconstructitems order prefab not found.");
        bot.SetOrder(new Order(deconOrderPrefab!, Identifier.Empty, null, orderGiver: null).WithManualPriority(CharacterInfo.HighestManualOrderPriority), isNewOrder: true, speak: false);

        yield return GameTestWait.Until(
            () => emptyBox.Removed,
            35f,
        "empty ammo box deconstructed by deconstructitems order");

        ctx.Assert(!fullBox.Removed, "Full ammo box must not be deconstructed.");
        ctx.Assert(!Item.DeconstructItems.Contains(fullBox), "Full ammo box must not be marked for deconstruction.");
    }

    private static IEnumerable<GameTestWait?> DeconstructDeliveryCrate(GameTestContext ctx)
    {
        ctx.RequireRunningRound();
        var sub = Submarine.MainSub!;
        var decon = FindDeconstructor(ctx, sub);
        var spawnHull = decon.Item.CurrentHull ?? Hull.HullList.FirstOrDefault(h => h.Submarine == sub);
        ctx.Assert(spawnHull != null, "No hull found near deconstructor.");

        var getBot = ctx.SpawnCrewBot("AutoDeconCrateBot", spawnHull!.WorldPosition);
        yield return GameTestWait.Until(() => getBot() != null, 10f, "spawn crew bot");

        var emptyCrateRef = ctx.SpawnItem("metalcrate", spawnHull.WorldPosition);
        var filledCrateRef = ctx.SpawnItem("metalcrate", spawnHull.WorldPosition);
        var missionCrateRef = ctx.SpawnItem("metalcrate", spawnHull.WorldPosition);
        yield return GameTestWait.Until(
            () => emptyCrateRef.IsSpawned && filledCrateRef.IsSpawned && missionCrateRef.IsSpawned,
            10f,
            "spawn crates");

        var emptyCrate = emptyCrateRef.Value!;
        var filledCrate = filledCrateRef.Value!;
        var missionCrate = missionCrateRef.Value!;

        missionCrate.AddTag(Tags.CargoMissionItem);

        var insideItemRef = ctx.SpawnItem("wrench", filledCrate.OwnInventory!);
        yield return GameTestWait.Until(() => insideItemRef.IsSpawned, 10f, "spawn item inside crate");

        AutoDeconstructSettings.SetDeconstructEmptyAmmoBoxesForTesting(false);
        AutoDeconstructSettings.SetDeconstructDeliveryCratesForTesting(true);
        ctx.OnCleanup(() =>
        {
            AutoDeconstructSettings.SetDeconstructEmptyAmmoBoxesForTesting(null);
            AutoDeconstructSettings.SetDeconstructDeliveryCratesForTesting(null);
        });

        ItemIndex.Rebuild();

        yield return GameTestWait.Until(
            () => Item.DeconstructItems.Contains(emptyCrate),
            10f,
            "empty delivery crate auto-marked for deconstruction");

        ctx.Assert(!Item.DeconstructItems.Contains(filledCrate), "Non-empty crate must not be marked for deconstruction.");
        ctx.Assert(!Item.DeconstructItems.Contains(missionCrate), "Cargo mission crate must not be marked for deconstruction.");

        var bot = getBot()!;
        var deconOrderPrefab = OrderPrefab.Prefabs["deconstructitems".ToIdentifier()];
        ctx.Assert(deconOrderPrefab != null, "deconstructitems order prefab not found.");
        bot.SetOrder(new Order(deconOrderPrefab!, Identifier.Empty, null, orderGiver: null).WithManualPriority(CharacterInfo.HighestManualOrderPriority), isNewOrder: true, speak: false);

        yield return GameTestWait.Until(
            () => emptyCrate.Removed,
            35f,
            "empty delivery crate deconstructed by deconstructitems order");

        ctx.Assert(!filledCrate.Removed, "Non-empty crate must not be deconstructed.");
        ctx.Assert(!missionCrate.Removed, "Cargo mission crate must not be deconstructed.");
    }

    private static Deconstructor FindDeconstructor(GameTestContext ctx, Submarine sub)
    {
        var decon = Item.ItemList
            .Where(i => !i.Removed && i.Submarine == sub)
            .Select(i => i.GetComponent<Deconstructor>())
            .FirstOrDefault(d => d != null && d.InputContainer != null);
        ctx.Assert(decon != null, "No onboard Deconstructor found on MainSub.");
        return decon!;
    }
}
#endif
