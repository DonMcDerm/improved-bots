using System;
using System.Collections.Generic;

namespace ImprovedBots.Core.AutoBuild;

/// <summary>
/// How an item can be carried by a bot in Barotrauma's inventory.
/// </summary>
public enum AutoBuildCarryKind
{
    /// <summary>Fits in general inventory (<c>InvSlotType.Any</c>, bag) and can also spill into free hands.</summary>
    General = 0,
    /// <summary>Only fits in a single hand slot (<c>LeftHand</c> or <c>RightHand</c>), e.g. turret ammo boxes.</summary>
    OneHandOnly = 1,
    /// <summary>Requires both hands (<c>LeftHand | RightHand</c>), e.g. railgun shells, depth charges, crates.</summary>
    TwoHanded = 2
}

/// <summary>
/// Snapshot of a bot's currently available carry slots for a single Auto-build run.
/// </summary>
public readonly record struct BotCarryCapacity(
    int FreeGeneralSlots,
    int FreeHandSlots)
{
    /// <summary>Default conservative capacity used when callers/tests omit explicit bot slot counts.</summary>
    public static readonly BotCarryCapacity Default = new(FreeGeneralSlots: 4, FreeHandSlots: 2);

    public int TotalGeneralPlusHandSlots => Math.Max(0, FreeGeneralSlots) + Math.Max(0, FreeHandSlots);
}

/// <summary>
/// Lightweight stack &amp; carry descriptor for a single item instance (ingredient, crafted output, or deconstruct target).
/// </summary>
public readonly record struct CarryItemSpec(
    string PrefabId,
    int Quality,
    int ConditionBucket,
    int MaxStackSizeChar,
    int MaxStackSizeContainer,
    AutoBuildCarryKind CarryKind);

/// <summary>
/// Expected single-item deconstruction output descriptor (per input item deconstructed).
/// </summary>
public readonly record struct DeconstructOutputSpec(
    string PrefabId,
    int CountPerItem,
    int MaxStackSizeChar,
    AutoBuildCarryKind CarryKind);

/// <summary>
/// Pure stack- and slot-aware single-trip batch capacity planner.
/// Verifies outbound carry fit, return carry fit (where consumed inputs have freed their slots for outputs),
/// and intermediate at-machine working-space fit so bots craft/deconstruct as much as possible in one run
/// without ever getting stuck with a full inventory.
/// </summary>
public static class BatchCapacityCalculator
{
    /// <summary>
    /// Computes how many inventory slots a list of items requires in a bot's inventory (or machine container),
    /// respecting stack sizes, quality/condition grouping, and hand-only / two-handed carry constraints.
    /// </summary>
    public static bool CanCarryInBotInventory(IReadOnlyList<CarryItemSpec> items, BotCarryCapacity capacity)
    {
        if (items == null || items.Count == 0) { return true; }

        int freeGeneral = Math.Max(0, capacity.FreeGeneralSlots);
        int freeHands = Math.Clamp(capacity.FreeHandSlots, 0, 2);

        int twoHandedCount = 0;
        int oneHandOnlyCount = 0;
        var generalGroups = new Dictionary<(string PrefabId, int Quality, int CondBucket, int MaxStack), int>();

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            switch (item.CarryKind)
            {
                case AutoBuildCarryKind.TwoHanded:
                    twoHandedCount++;
                    break;
                case AutoBuildCarryKind.OneHandOnly:
                    oneHandOnlyCount++;
                    break;
                default:
                    int maxStack = Math.Max(1, item.MaxStackSizeChar);
                    var key = (item.PrefabId.ToLowerInvariant(), item.Quality, item.ConditionBucket, maxStack);
                    generalGroups[key] = generalGroups.TryGetValue(key, out int existing) ? existing + 1 : 1;
                    break;
            }
        }

        // Two-handed items occupy both hands; cannot carry >1 two-handed item or mix with one-hand-only items.
        if (twoHandedCount > 1) { return false; }
        if (twoHandedCount == 1)
        {
            if (freeHands < 2 || oneHandOnlyCount > 0) { return false; }
            freeHands = 0;
        }

        // One-hand-only items (e.g. ammo boxes) require dedicated free hand slots.
        if (oneHandOnlyCount > freeHands) { return false; }
        freeHands -= oneHandOnlyCount;

        // General items fill FreeGeneralSlots first, then may spill into remaining free hand slots.
        int generalSlotsNeeded = 0;
        foreach (var kvp in generalGroups)
        {
            int count = kvp.Value;
            int maxStack = kvp.Key.MaxStack;
            generalSlotsNeeded += (count + maxStack - 1) / maxStack;
        }

        return generalSlotsNeeded <= freeGeneral + freeHands;
    }

    /// <summary>
    /// Computes how many slots a set of items occupies inside a machine container (Fabricator/Deconstructor).
    /// </summary>
    public static int CountMachineContainerSlots(IReadOnlyList<CarryItemSpec> items)
    {
        if (items == null || items.Count == 0) { return 0; }

        var groups = new Dictionary<(string PrefabId, int Quality, int CondBucket, int MaxStack), int>();
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            int maxStack = Math.Max(1, item.MaxStackSizeContainer);
            var key = (item.PrefabId.ToLowerInvariant(), item.Quality, item.ConditionBucket, maxStack);
            groups[key] = groups.TryGetValue(key, out int existing) ? existing + 1 : 1;
        }

        int slots = 0;
        foreach (var kvp in groups)
        {
            int count = kvp.Value;
            int maxStack = kvp.Key.MaxStack;
            slots += (count + maxStack - 1) / maxStack;
        }
        return slots;
    }

    /// <summary>
    /// Evaluates whether a batch of <paramref name="craftsCount"/> crafts can be completed in a single trip:
    /// 1) Outbound trip: all off-machine inputs for crafts 1..K fit in the bot's inventory.
    /// 2) Return trip: all K * outputPerCraft finished items fit in the bot's inventory (inputs are consumed!).
    /// 3) Working space at the fabricator: for each intermediate craft step m (1..K-1), after depositing as many
    ///    remaining inputs as fit into <paramref name="fabricatorInputCapacity"/>, any overflow inputs still held
    ///    by the bot plus the m * outputPerCraft finished outputs fit in the bot's inventory.
    /// </summary>
    public static bool CanCompleteBuildBatchInSingleTrip(
        int craftsCount,
        IReadOnlyList<IReadOnlyList<CarryItemSpec>> perCraftOffMachineInputs,
        string outputPrefabId,
        int outputPerCraft,
        int outputMaxStackSizeChar,
        AutoBuildCarryKind outputCarryKind,
        BotCarryCapacity botCapacity,
        int fabricatorInputCapacity = 5)
    {
        if (craftsCount <= 0) { return false; }
        if (perCraftOffMachineInputs == null || perCraftOffMachineInputs.Count < craftsCount) { return false; }

        // 1. Outbound carry check: all off-machine inputs for all K crafts.
        var allOutbound = new List<CarryItemSpec>();
        for (int c = 0; c < craftsCount; c++)
        {
            var craftInputs = perCraftOffMachineInputs[c];
            for (int i = 0; i < craftInputs.Count; i++)
            {
                allOutbound.Add(craftInputs[i]);
            }
        }

        if (!CanCarryInBotInventory(allOutbound, botCapacity))
        {
            return false;
        }

        // 2. Return carry check: all K * outputPerCraft outputs (inputs have been consumed and freed!).
        int totalOutputs = craftsCount * Math.Max(1, outputPerCraft);
        var allOutputs = BuildOutputSpecs(outputPrefabId, totalOutputs, outputMaxStackSizeChar, outputCarryKind);
        if (!CanCarryInBotInventory(allOutputs, botCapacity))
        {
            return false;
        }

        // Single craft always works once outbound & return fit (machine holds craft 1's inputs while crafting).
        if (craftsCount == 1)
        {
            return true;
        }

        // 3. Intermediate working-space check at the fabricator for steps m = 1..K-1.
        // After m crafts complete, crafts m..K-1 still have inputs; up to fabricatorInputCapacity slots of those
        // inputs can sit inside fab.InputContainer, leaving only overflow inputs in the bot's inventory alongside
        // the m * outputPerCraft outputs already pulled from fab.OutputContainer.
        int fabCap = Math.Max(1, fabricatorInputCapacity);
        for (int completed = 1; completed < craftsCount; completed++)
        {
            var remainingInputs = new List<CarryItemSpec>();
            for (int c = completed; c < craftsCount; c++)
            {
                var craftInputs = perCraftOffMachineInputs[c];
                for (int i = 0; i < craftInputs.Count; i++)
                {
                    remainingInputs.Add(craftInputs[i]);
                }
            }

            // Compute how many remaining inputs overflow the fabricator's InputContainer.
            var overflowInputs = ComputeOverflowAfterMachineDeposit(remainingInputs, fabCap);
            var outputsSoFar = BuildOutputSpecs(
                outputPrefabId,
                completed * Math.Max(1, outputPerCraft),
                outputMaxStackSizeChar,
                outputCarryKind);

            var combinedInBot = new List<CarryItemSpec>(overflowInputs.Count + outputsSoFar.Count);
            combinedInBot.AddRange(overflowInputs);
            combinedInBot.AddRange(outputsSoFar);

            if (!CanCarryInBotInventory(combinedInBot, botCapacity))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Evaluates whether a batch of <paramref name="itemsToDeconstruct"/> can be carried to a deconstructor
    /// and (when <paramref name="mustCarryOutputsHome"/> is true, e.g. on an outpost deconstructor)
    /// have all deconstruction outputs carried back in a single trip.
    /// </summary>
    public static bool CanCompleteDeconstructBatchInSingleTrip(
        IReadOnlyList<CarryItemSpec> itemsToDeconstruct,
        IReadOnlyList<DeconstructOutputSpec> outputsPerItem,
        BotCarryCapacity botCapacity,
        bool mustCarryOutputsHome,
        int deconstructorInputCapacity = 5)
    {
        if (itemsToDeconstruct == null || itemsToDeconstruct.Count == 0) { return false; }

        // 1. Outbound carry check.
        if (!CanCarryInBotInventory(itemsToDeconstruct, botCapacity))
        {
            return false;
        }

        if (!mustCarryOutputsHome)
        {
            // Onboard deconstructor: cap at what fits in bot carry (and at most 2x input capacity so bot doesn't hoard).
            return itemsToDeconstruct.Count <= Math.Max(1, deconstructorInputCapacity * 2);
        }

        // 2. Return carry check for outpost deconstructor: all outputs from all K items must fit in bot inventory.
        var allOutputs = BuildDeconstructOutputSpecs(itemsToDeconstruct.Count, outputsPerItem);
        if (!CanCarryInBotInventory(allOutputs, botCapacity))
        {
            return false;
        }

        // 3. Intermediate check while feeding the outpost deconstructor.
        int deconCap = Math.Max(1, deconstructorInputCapacity);
        for (int completed = 1; completed < itemsToDeconstruct.Count; completed++)
        {
            var remaining = new List<CarryItemSpec>(itemsToDeconstruct.Count - completed);
            for (int i = completed; i < itemsToDeconstruct.Count; i++)
            {
                remaining.Add(itemsToDeconstruct[i]);
            }

            var overflow = ComputeOverflowAfterMachineDeposit(remaining, deconCap);
            var outputsSoFar = BuildDeconstructOutputSpecs(completed, outputsPerItem);
            var combined = new List<CarryItemSpec>(overflow.Count + outputsSoFar.Count);
            combined.AddRange(overflow);
            combined.AddRange(outputsSoFar);

            if (!CanCarryInBotInventory(combined, botCapacity))
            {
                return false;
            }
        }

        return true;
    }

    private static List<CarryItemSpec> BuildOutputSpecs(
        string prefabId,
        int count,
        int maxStackSizeChar,
        AutoBuildCarryKind carryKind)
    {
        var list = new List<CarryItemSpec>(count);
        for (int i = 0; i < count; i++)
        {
            list.Add(new CarryItemSpec(
                prefabId,
                Quality: 0,
                ConditionBucket: 100,
                MaxStackSizeChar: Math.Max(1, maxStackSizeChar),
                MaxStackSizeContainer: Math.Max(1, maxStackSizeChar),
                CarryKind: carryKind));
        }
        return list;
    }

    private static List<CarryItemSpec> BuildDeconstructOutputSpecs(
        int itemCount,
        IReadOnlyList<DeconstructOutputSpec> outputsPerItem)
    {
        var list = new List<CarryItemSpec>();
        if (outputsPerItem == null) { return list; }

        for (int o = 0; o < outputsPerItem.Count; o++)
        {
            var spec = outputsPerItem[o];
            int total = itemCount * Math.Max(1, spec.CountPerItem);
            for (int k = 0; k < total; k++)
            {
                list.Add(new CarryItemSpec(
                    spec.PrefabId,
                    Quality: 0,
                    ConditionBucket: 100,
                    MaxStackSizeChar: Math.Max(1, spec.MaxStackSizeChar),
                    MaxStackSizeContainer: Math.Max(1, spec.MaxStackSizeChar),
                    CarryKind: spec.CarryKind));
            }
        }
        return list;
    }

    private static List<CarryItemSpec> ComputeOverflowAfterMachineDeposit(
        List<CarryItemSpec> remainingInputs,
        int machineCapacity)
    {
        if (remainingInputs.Count == 0) { return remainingInputs; }

        // Simulate stacking items into machine slots up to machineCapacity.
        var slots = new List<(string PrefabId, int Quality, int CondBucket, int MaxStack, int Count)>(machineCapacity);
        var overflow = new List<CarryItemSpec>();

        for (int i = 0; i < remainingInputs.Count; i++)
        {
            var item = remainingInputs[i];
            string id = item.PrefabId.ToLowerInvariant();
            int maxStack = Math.Max(1, item.MaxStackSizeContainer);

            bool placed = false;
            for (int s = 0; s < slots.Count; s++)
            {
                var slot = slots[s];
                if (slot.PrefabId == id &&
                    slot.Quality == item.Quality &&
                    slot.CondBucket == item.ConditionBucket &&
                    slot.Count < slot.MaxStack)
                {
                    slots[s] = (slot.PrefabId, slot.Quality, slot.CondBucket, slot.MaxStack, slot.Count + 1);
                    placed = true;
                    break;
                }
            }

            if (!placed && slots.Count < machineCapacity)
            {
                slots.Add((id, item.Quality, item.ConditionBucket, maxStack, 1));
                placed = true;
            }

            if (!placed)
            {
                overflow.Add(item);
            }
        }

        return overflow;
    }
}
