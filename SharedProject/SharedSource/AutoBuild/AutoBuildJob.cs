using System;
using System.Collections.Generic;
using ImprovedBots.Core.AutoBuild;
using Barotrauma;
using Barotrauma.Items.Components;

namespace ImprovedBots.AutoBuild;

public enum AutoBuildJobPhase
{
    GatheringIngredients,
    ClearingMachine,
    StartingFabricator,
    WaitingForFabricator,
    CollectingOutput,
    StoringOutput,
    DeconstructingItem,
    WaitingForDeconstructor,
    Completed,
    Cancelled
}

/// <summary>
/// Stateful runtime job owned by <see cref="AutoBuildCoordinator"/> tracking an in-flight
/// Build, QualityReplace, or DeconstructExcess operation across bot interruptions and fabricator completion.
/// </summary>
public sealed class AutoBuildJob
{
    public Guid Id { get; } = Guid.NewGuid();
    public AutoBuildActionKind Kind { get; init; }
    public string PrefabId { get; init; } = string.Empty;
    public uint RecipeHash { get; init; }
    public ushort MachineItemId { get; set; }
    public ushort? AssignedBotId { get; set; }
    public ushort? PreferredCollectorBotId { get; set; }
    public AutoBuildJobPhase Phase { get; set; }

    public List<ushort> ReservedIngredientIds { get; } = new();
    public List<ushort> ProducedItemIds { get; } = new();
    public HashSet<ushort> PreExistingDeconOutputIds { get; } = new();
    public List<ushort> TargetDeconstructItemIds { get; } = new();

    public ushort? TargetOldItemId { get; set; }
    public int TargetOldItemQuality { get; set; }
    public ushort? TargetDeconstructItemId { get; set; }

    public int BotCapabilitySignature { get; set; }
    public int BatchOutputAmount { get; set; } = 1;
    public int SingleCraftOutputAmount { get; set; } = 1;
    public int CraftsPlanned { get; set; } = 1;
    public int CraftsCompleted { get; set; }
    public int ProducedCountBeforeCurrentCraft { get; set; }
    public bool CurrentCraftCounted { get; set; }
    public bool AnnouncedStart { get; set; }
    public bool PreExistingDeconSnapshotTaken { get; set; }
    public double PowerLostSince { get; set; }
    public double? FabricationFinishedAt { get; set; }
    public bool FabricationStarted { get; set; }

    public bool HasRemainingCrafts => CraftsCompleted < CraftsPlanned;

    public int RemainingPlannedBuildUnits =>
        Math.Max(0, CraftsPlanned - CraftsCompleted) * Math.Max(1, SingleCraftOutputAmount) + ProducedItemIds.Count;

    public Fabricator? HookedFabricator { get; set; }
    public Action<Item, Character>? OnItemFabricatedHandler { get; set; }
}
