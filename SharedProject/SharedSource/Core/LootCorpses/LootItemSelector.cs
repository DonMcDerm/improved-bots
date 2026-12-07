using System;
using System.Collections.Generic;

namespace ImprovedBots.Core.LootCorpses;

public enum LootCorpsesPhase
{
    GrabbingScooter,
    SelectingCorpse,
    GoingToCorpse,
    LootingCorpse,
    ReturningToSub,
    MovingToDryHull,
    StowingDivingSuit,
    DroppingLoot,
    ReturningScooter,
    Completed,
    Aborted
}

public readonly record struct LootCandidateItem(
    ushort ItemId,
    string PrefabId,
    int Quality,
    float ConditionRatio,
    int MaxStackSize,
    bool IsIdCard,
    bool IsUnstorableOrBulky,
    bool CanFitInAnyPocket);

public sealed class BotSlotState
{
    public ushort ContainerId { get; init; } // 0 = character InvSlotType.Any
    public int SlotIndex { get; init; }
    public bool IsStorageContainer { get; init; }
    public string? ExistingPrefabId { get; set; }
    public int ExistingCount { get; set; }
    public int MaxStackSize { get; set; } = 1;
    public int? ExistingQuality { get; set; }
    public float? ExistingConditionRatio { get; set; }
    public Func<ushort, bool>? CanAcceptItem { get; init; }

    public BotSlotState Clone() => new()
    {
        ContainerId = ContainerId,
        SlotIndex = SlotIndex,
        IsStorageContainer = IsStorageContainer,
        ExistingPrefabId = ExistingPrefabId,
        ExistingCount = ExistingCount,
        MaxStackSize = MaxStackSize,
        ExistingQuality = ExistingQuality,
        ExistingConditionRatio = ExistingConditionRatio,
        CanAcceptItem = CanAcceptItem
    };
}

public readonly record struct LootPlacementPlan(
    ushort ItemId,
    ushort TargetContainerId, // 0 = character InvSlotType.Any
    int TargetSlotIndex,
    bool StacksOntoExisting);

public sealed record LootPlanResult(
    IReadOnlyList<LootPlacementPlan> Placements,
    bool RanOutOfSpace,
    int SkippedUnstorableCount);

/// <summary>
/// Pure 3-tier item prioritization (partial stack top-off -> carried stackable prefab -> other items)
/// and storage-container-first placement planner.
/// </summary>
public static class LootItemSelector
{
    public static bool IsLootableItem(in LootCandidateItem item)
    {
        if (item.IsIdCard || item.IsUnstorableOrBulky || item.ConditionRatio <= 0f)
        {
            return false;
        }

        return !string.IsNullOrEmpty(item.PrefabId);
    }

    public static bool AreConditionsStackCompatible(float aRatio, float bRatio)
    {
        bool aFull = aRatio >= 0.9999f;
        bool bFull = bRatio >= 0.9999f;
        if (aFull && bFull) { return true; }

        bool aZero = aRatio <= 0.0001f;
        bool bZero = bRatio <= 0.0001f;
        return aZero && bZero;
    }

    public static bool CanStackIntoSlot(in LootCandidateItem item, BotSlotState slot)
    {
        if (item.MaxStackSize <= 1 || slot.ExistingCount <= 0)
        {
            return false;
        }

        if (!string.Equals(slot.ExistingPrefabId, item.PrefabId, StringComparison.Ordinal))
        {
            return false;
        }

        int effectiveMax = Math.Min(item.MaxStackSize, slot.MaxStackSize);
        if (slot.ExistingCount >= effectiveMax)
        {
            return false;
        }

        if (slot.ExistingQuality.HasValue && slot.ExistingQuality.Value != item.Quality)
        {
            return false;
        }

        if (slot.ExistingConditionRatio.HasValue &&
            !AreConditionsStackCompatible(slot.ExistingConditionRatio.Value, item.ConditionRatio))
        {
            return false;
        }

        return slot.CanAcceptItem == null || slot.CanAcceptItem(item.ItemId);
    }

    public static bool CanPlaceInEmptySlot(in LootCandidateItem item, BotSlotState slot)
    {
        if (slot.ExistingCount > 0)
        {
            return false;
        }

        if (!slot.IsStorageContainer && !item.CanFitInAnyPocket)
        {
            return false;
        }

        return slot.CanAcceptItem == null || slot.CanAcceptItem(item.ItemId);
    }

    public static bool HasAnyEmptySlot(IReadOnlyList<BotSlotState> slots)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i].ExistingCount == 0)
            {
                return true;
            }
        }
        return false;
    }

    public static bool CanAnyItemFit(IReadOnlyList<LootCandidateItem> items, IReadOnlyList<BotSlotState> slots)
    {
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (!IsLootableItem(in item)) { continue; }

            for (int j = 0; j < slots.Count; j++)
            {
                var slot = slots[j];
                if (CanStackIntoSlot(in item, slot) || CanPlaceInEmptySlot(in item, slot))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static LootPlanResult PlanLooting(
        IReadOnlyList<LootCandidateItem> corpseItems,
        IReadOnlyList<BotSlotState> initialBotSlots)
    {
        var workingSlots = new List<BotSlotState>(initialBotSlots.Count);
        var carriedPrefabs = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < initialBotSlots.Count; i++)
        {
            var cloned = initialBotSlots[i].Clone();
            workingSlots.Add(cloned);
            if (cloned.ExistingCount > 0 && !string.IsNullOrEmpty(cloned.ExistingPrefabId))
            {
                carriedPrefabs.Add(cloned.ExistingPrefabId);
            }
        }

        var remaining = new List<LootCandidateItem>(corpseItems.Count);
        int skippedCount = 0;
        for (int i = 0; i < corpseItems.Count; i++)
        {
            var item = corpseItems[i];
            if (IsLootableItem(in item))
            {
                remaining.Add(item);
            }
            else
            {
                skippedCount++;
            }
        }

        var placements = new List<LootPlacementPlan>();
        bool ranOutOfSpace = false;

        while (remaining.Count > 0)
        {
            int bestIndex = -1;
            int bestTier = int.MaxValue;
            BotSlotState? bestTargetSlot = null;
            bool bestStacksOntoExisting = false;

            for (int i = 0; i < remaining.Count; i++)
            {
                var candidate = remaining[i];
                var stackSlot = FindBestStackSlot(in candidate, workingSlots);
                var emptySlot = stackSlot == null ? FindBestEmptySlot(in candidate, workingSlots) : null;
                var targetSlot = stackSlot ?? emptySlot;

                if (targetSlot == null)
                {
                    continue;
                }

                int tier;
                if (stackSlot != null)
                {
                    tier = 0;
                }
                else if (candidate.MaxStackSize > 1 && carriedPrefabs.Contains(candidate.PrefabId))
                {
                    tier = 1;
                }
                else
                {
                    tier = 2;
                }

                if (bestIndex < 0 ||
                    tier < bestTier ||
                    (tier == bestTier && CompareSameTier(in candidate, remaining[bestIndex]) < 0))
                {
                    bestIndex = i;
                    bestTier = tier;
                    bestTargetSlot = targetSlot;
                    bestStacksOntoExisting = stackSlot != null;
                }
            }

            if (bestIndex < 0 || bestTargetSlot == null)
            {
                ranOutOfSpace = remaining.Count > 0;
                break;
            }

            var chosen = remaining[bestIndex];
            remaining.RemoveAt(bestIndex);

            placements.Add(new LootPlacementPlan(
                chosen.ItemId,
                bestTargetSlot.ContainerId,
                bestTargetSlot.SlotIndex,
                bestStacksOntoExisting));

            if (bestStacksOntoExisting)
            {
                bestTargetSlot.ExistingCount++;
            }
            else
            {
                bestTargetSlot.ExistingPrefabId = chosen.PrefabId;
                bestTargetSlot.ExistingCount = 1;
                bestTargetSlot.MaxStackSize = Math.Max(1, chosen.MaxStackSize);
                bestTargetSlot.ExistingQuality = chosen.Quality;
                bestTargetSlot.ExistingConditionRatio = chosen.ConditionRatio;
                carriedPrefabs.Add(chosen.PrefabId);
            }
        }

        return new LootPlanResult(placements, ranOutOfSpace, skippedCount);
    }

    private static BotSlotState? FindBestStackSlot(in LootCandidateItem item, List<BotSlotState> slots)
    {
        BotSlotState? pocketMatch = null;
        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (!CanStackIntoSlot(in item, slot)) { continue; }
            if (slot.IsStorageContainer)
            {
                return slot;
            }
            pocketMatch ??= slot;
        }
        return pocketMatch;
    }

    private static BotSlotState? FindBestEmptySlot(in LootCandidateItem item, List<BotSlotState> slots)
    {
        BotSlotState? pocketMatch = null;
        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (!CanPlaceInEmptySlot(in item, slot)) { continue; }
            if (slot.IsStorageContainer)
            {
                return slot;
            }
            pocketMatch ??= slot;
        }
        return pocketMatch;
    }

    private static int CompareSameTier(in LootCandidateItem a, in LootCandidateItem b)
    {
        int qualityCmp = b.Quality.CompareTo(a.Quality);
        if (qualityCmp != 0) { return qualityCmp; }

        int prefabCmp = string.CompareOrdinal(a.PrefabId, b.PrefabId);
        if (prefabCmp != 0) { return prefabCmp; }

        return a.ItemId.CompareTo(b.ItemId);
    }
}
