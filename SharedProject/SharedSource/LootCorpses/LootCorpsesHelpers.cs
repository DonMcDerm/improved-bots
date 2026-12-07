using System;
using System.Collections.Generic;
using System.Linq;
using ImprovedBots.Core.LootCorpses;
using ImprovedBots.Loadout;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace ImprovedBots.LootCorpses;

/// <summary>
/// Barotrauma adapters for sub bounds, corpse filtering, recursive corpse item enumeration,
/// carried storage container discovery, transfer execution, and safety/suit checks.
/// </summary>
public static class LootCorpsesHelpers
{
    public readonly record struct StorageContainerInfo(
        Item ContainerItem,
        ItemContainer Container,
        List<int> AllowedSlotIndices);

    public static Submarine? ResolveHomeSub(Character bot, out HashSet<Submarine> allowedSubs)
    {
        allowedSubs = LoadoutHelpers.GetAllowedSubmarines(bot);
        if (bot.Submarine != null && allowedSubs.Contains(bot.Submarine))
        {
            return bot.Submarine;
        }

        if (Submarine.MainSub != null && allowedSubs.Contains(Submarine.MainSub))
        {
            return Submarine.MainSub;
        }

        return allowedSubs.FirstOrDefault() ?? Submarine.MainSub;
    }

    public static WorldBounds GetSubWorldBounds(Submarine sub)
    {
        Rectangle borders = sub.GetDockedBorders(ignoreOutposts: true);
        float minX = sub.WorldPosition.X + borders.X;
        float maxX = minX + borders.Width;
        float minY = sub.WorldPosition.Y + borders.Y - borders.Height;
        float maxY = minY + borders.Height;
        return new WorldBounds(minX, minY, maxX, maxY);
    }

    public static bool IsEligibleCorpseCharacter(Character corpse, Character bot, HashSet<Submarine> allowedSubs)
    {
        if (corpse == null || corpse.Removed || !corpse.Enabled || !corpse.IsDead || corpse == bot)
        {
            return false;
        }

        if (corpse.TeamID == bot.TeamID || corpse.TeamID == CharacterTeamType.FriendlyNPC)
        {
            return false;
        }

        if (corpse.CurrentHull != null && corpse.Submarine != null)
        {
            if (allowedSubs.Contains(corpse.Submarine) ||
                corpse.Submarine.Info.IsOutpost ||
                corpse.Submarine.TeamID == CharacterTeamType.FriendlyNPC)
            {
                return false;
            }
        }

        return corpse.Inventory != null && corpse.IsInventoryAccessibleTo(bot);
    }

    public static bool IsUnstorableOrBulky(Item item)
    {
        if (item == null || item.Removed) { return true; }
        return !item.AllowedSlots.Contains(InvSlotType.Any);
    }

    public static List<Item> EnumerateLootableCorpseItems(Character corpse, Character bot)
    {
        var result = new List<Item>();
        if (corpse?.Inventory == null) { return result; }

        var seenIds = new HashSet<ushort>();
        var inv = corpse.Inventory;
        for (int i = 0; i < inv.Capacity; i++)
        {
            if (CharacterInventory.HealthInterfaceSlots.HasFlag(inv.SlotTypes[i]))
            {
                continue;
            }

            foreach (Item item in inv.GetItemsAt(i))
            {
                CollectLootableFromCorpseItem(item, bot, seenIds, result, depth: 0);
            }
        }

        return result;
    }

    private static void CollectLootableFromCorpseItem(
        Item item,
        Character bot,
        HashSet<ushort> seenIds,
        List<Item> result,
        int depth)
    {
        if (item == null || item.Removed || depth > 4 || !seenIds.Add(item.ID))
        {
            return;
        }

        if (item.GetComponent<Pickable>() == null ||
            !item.IsInteractable(bot) ||
            item.IsHidden ||
            item.IsStuckInHandSlot)
        {
            return;
        }

        bool isIdCard = LoadoutHelpers.IsIdCard(item.Prefab);
        bool isBulkyOrWearableOnly = IsUnstorableOrBulky(item);

        if (!isIdCard && !isBulkyOrWearableOnly)
        {
            if (item.ConditionPercentage > 0f)
            {
                result.Add(item);
            }
            return;
        }

        // Un-storable wearables/containers (e.g. corpse's diving suit or backpack):
        // extract lootable contents rather than taking the container itself.
        if (item.OwnInventory?.Container is { DrawInventory: true } container)
        {
            for (int i = 0; i < container.Inventory.Capacity; i++)
            {
                foreach (Item nested in container.Inventory.GetItemsAt(i))
                {
                    CollectLootableFromCorpseItem(nested, bot, seenIds, result, depth + 1);
                }
            }
        }
    }

    public static List<CorpseCandidateSnapshot> GatherCorpseSnapshots(
        Character bot,
        HashSet<Submarine> allowedSubs,
        out Dictionary<ushort, Character> corpseById)
    {
        var snapshots = new List<CorpseCandidateSnapshot>();
        corpseById = new Dictionary<ushort, Character>();

        var chars = Character.CharacterList;
        for (int i = 0; i < chars.Count; i++)
        {
            var corpse = chars[i];
            if (!IsEligibleCorpseCharacter(corpse, bot, allowedSubs))
            {
                continue;
            }

            var lootable = EnumerateLootableCorpseItems(corpse, bot);
            if (lootable.Count == 0)
            {
                continue;
            }

            corpseById[corpse.ID] = corpse;
            snapshots.Add(new CorpseCandidateSnapshot(
                corpse.ID,
                corpse.WorldPosition.X,
                corpse.WorldPosition.Y,
                HasLootableItems: true,
                IsFriendlyCrewOrOutpostNpc: false,
                IsInAllowedSubOrOutpost: false));
        }

        return snapshots;
    }

    public static List<StorageContainerInfo> GetBotStorageContainers(Character bot)
    {
        var result = new List<StorageContainerInfo>();
        if (bot?.Inventory == null) { return result; }

        var seen = new HashSet<ushort>();

        // Bag slot first, then any other carried storage containers (toolbelts, crates, cargo scooters).
        int bagSlot = bot.Inventory.FindLimbSlot(InvSlotType.Bag);
        if (bagSlot >= 0 && bot.Inventory.GetItemAt(bagSlot) is { } bagItem)
        {
            TryAddStorageContainer(bagItem, seen, result);
        }

        for (int i = 0; i < bot.Inventory.Capacity; i++)
        {
            foreach (Item item in bot.Inventory.GetItemsAt(i))
            {
                TryAddStorageContainer(item, seen, result);
            }
        }

        return result;
    }

    private static void TryAddStorageContainer(
        Item item,
        HashSet<ushort> seen,
        List<StorageContainerInfo> result)
    {
        if (item == null || item.Removed || !seen.Add(item.ID)) { return; }

        var container = item.GetComponent<ItemContainer>();
        if (container == null ||
            !container.DrawInventory ||
            !container.AllowDragAndDrop ||
            container.AutoInject)
        {
            return;
        }

        if (item.HasTag(Tags.HeavyDivingGear) ||
            item.HasTag(Tags.LightDivingGear) ||
            item.HasTag(Tags.Weapon) ||
            item.GetComponent<RangedWeapon>() != null ||
            item.GetComponent<RepairTool>() != null ||
            item.GetComponent<WifiComponent>() != null ||
            item.Components.Any(c => c.GetType().Name is "MeleeWeapon" or "Sprayer" or "Sonar" or "StatusMonitor"))
        {
            return;
        }

        var allowedSlots = new List<int>();
        bool isScooter = item.HasTag(Tags.Scooter);
        int batterySubSlot = isScooter && container.HasSubContainers
            ? (container.FindSuitableSubContainerIndex(Tags.MobileBattery) ?? -1)
            : -1;

        for (int i = 0; i < container.Capacity; i++)
        {
            if (isScooter && (i == batterySubSlot || IsBatteryOnlySlot(container, i)))
            {
                continue;
            }
            allowedSlots.Add(i);
        }

        if (allowedSlots.Count > 0)
        {
            result.Add(new StorageContainerInfo(item, container, allowedSlots));
        }
    }

    private static bool IsBatteryOnlySlot(ItemContainer container, int slotIndex)
    {
        if (!ItemPrefab.Prefabs.TryGet("batterycell".ToIdentifier(), out var batteryPrefab) ||
            !ItemPrefab.Prefabs.TryGet("wrench".ToIdentifier(), out var wrenchPrefab))
        {
            return false;
        }

        return container.CanBeContained(batteryPrefab, slotIndex) &&
               !container.CanBeContained(wrenchPrefab, slotIndex);
    }

    public static List<LootCandidateItem> ToCandidateItems(IReadOnlyList<Item> items)
    {
        var list = new List<LootCandidateItem>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item == null || item.Removed || item.Prefab == null) { continue; }

            float maxHealth = Math.Max(1f, item.MaxCondition);
            float condRatio = Math.Clamp(item.Condition / maxHealth, 0f, 1f);
            bool isIdCard = LoadoutHelpers.IsIdCard(item.Prefab);
            bool isUnstorable = IsUnstorableOrBulky(item);

            list.Add(new LootCandidateItem(
                item.ID,
                item.Prefab.Identifier.Value,
                item.Quality,
                condRatio,
                item.Prefab.GetMaxStackSize(item.ParentInventory),
                isIdCard,
                isUnstorable,
                item.AllowedSlots.Contains(InvSlotType.Any)));
        }
        return list;
    }

    public static List<BotSlotState> BuildBotSlotSnapshots(
        Character bot,
        IReadOnlyList<Item> candidateItems,
        out Dictionary<ushort, ItemInventory> containerMap)
    {
        var slots = new List<BotSlotState>();
        containerMap = new Dictionary<ushort, ItemInventory>();

        var itemById = new Dictionary<ushort, Item>(candidateItems.Count);
        for (int i = 0; i < candidateItems.Count; i++)
        {
            var it = candidateItems[i];
            if (it != null) { itemById[it.ID] = it; }
        }

        var storageContainers = GetBotStorageContainers(bot);
        for (int cIdx = 0; cIdx < storageContainers.Count; cIdx++)
        {
            var info = storageContainers[cIdx];
            var inv = info.Container.Inventory;
            containerMap[info.ContainerItem.ID] = inv;

            for (int sIdx = 0; sIdx < info.AllowedSlotIndices.Count; sIdx++)
            {
                int slotIndex = info.AllowedSlotIndices[sIdx];
                var itemsInSlot = inv.GetItemsAt(slotIndex);
                Item? first = itemsInSlot.FirstOrDefault();

                slots.Add(new BotSlotState
                {
                    ContainerId = info.ContainerItem.ID,
                    SlotIndex = slotIndex,
                    IsStorageContainer = true,
                    ExistingPrefabId = first?.Prefab?.Identifier.Value,
                    ExistingCount = itemsInSlot.Count(),
                    MaxStackSize = first?.Prefab?.GetMaxStackSize(inv) ?? info.Container.MaxStackSize,
                    ExistingQuality = first?.Quality,
                    ExistingConditionRatio = first != null ? Math.Clamp(first.Condition / Math.Max(1f, first.MaxCondition), 0f, 1f) : null,
                    CanAcceptItem = id =>
                        itemById.TryGetValue(id, out var candidate) &&
                        info.Container.CanBeContained(candidate, slotIndex) &&
                        inv.CanBePutInSlot(candidate, slotIndex)
                });
            }
        }

        if (bot?.Inventory != null)
        {
            var charInv = bot.Inventory;
            for (int i = 0; i < charInv.Capacity; i++)
            {
                if (charInv.SlotTypes[i] != InvSlotType.Any) { continue; }
                int slotIndex = i;
                var itemsInSlot = charInv.GetItemsAt(slotIndex);
                Item? first = itemsInSlot.FirstOrDefault();

                slots.Add(new BotSlotState
                {
                    ContainerId = 0,
                    SlotIndex = slotIndex,
                    IsStorageContainer = false,
                    ExistingPrefabId = first?.Prefab?.Identifier.Value,
                    ExistingCount = itemsInSlot.Count(),
                    MaxStackSize = first?.Prefab?.GetMaxStackSize(charInv) ?? 64,
                    ExistingQuality = first?.Quality,
                    ExistingConditionRatio = first != null ? Math.Clamp(first.Condition / Math.Max(1f, first.MaxCondition), 0f, 1f) : null,
                    CanAcceptItem = id =>
                        itemById.TryGetValue(id, out var candidate) &&
                        charInv.CanBePutInSlot(candidate, slotIndex)
                });
            }
        }

        return slots;
    }

    public static bool TryExecuteTransfer(
        Character bot,
        Item item,
        LootPlacementPlan plan,
        Dictionary<ushort, ItemInventory> containerMap)
    {
        if (bot?.Inventory == null || item == null || item.Removed) { return false; }

        if (plan.TargetContainerId == 0)
        {
            if (bot.Inventory.TryPutItem(item, plan.TargetSlotIndex, allowSwapping: false, allowCombine: true, user: bot, createNetworkEvent: true))
            {
                return true;
            }
        }
        else if (containerMap.TryGetValue(plan.TargetContainerId, out var targetInv))
        {
            if (targetInv.TryPutItem(item, plan.TargetSlotIndex, allowSwapping: false, allowCombine: true, user: bot, createNetworkEvent: true))
            {
                return true;
            }
        }

        // Fallback if slot shifted mid-frame: try any storage container, then Any pockets.
        foreach (var inv in containerMap.Values)
        {
            if (inv.TryPutItem(item, user: bot, createNetworkEvent: true))
            {
                return true;
            }
        }

        return item.AllowedSlots.Contains(InvSlotType.Any) &&
               bot.Inventory.TryPutItem(item, bot, CharacterInventory.AnySlot, createNetworkEvent: true);
    }

    public static bool IsLowOxygenOrHealth(Character bot)
    {
        if (bot == null || bot.Removed || bot.IsDead) { return true; }
        if (bot.HealthPercentage < LootCorpsesConfig.MinHealthAbortPercent)
        {
            return true;
        }

        if (bot.IsImmuneToPressure) { return false; }

        float totalOxygenRatio = 0f;
        if (bot.Inventory != null)
        {
            var suit = bot.Inventory.FindEquippedItemByTag(Tags.HeavyDivingGear);
            if (suit?.OwnInventory != null)
            {
                foreach (Item contained in suit.OwnInventory.AllItems)
                {
                    if (contained.HasTag(Tags.OxygenSource) && contained.Condition > 0f)
                    {
                        totalOxygenRatio += contained.ConditionPercentage / 100f;
                    }
                }
            }

            foreach (Item item in bot.Inventory.FindAllItems(it => it.HasTag(Tags.OxygenSource) && it.Condition > 0f, recursive: true))
            {
                if (item.ParentInventory == suit?.OwnInventory) { continue; }
                totalOxygenRatio += item.ConditionPercentage / 100f;
            }
        }

        return totalOxygenRatio < LootCorpsesConfig.MinOxygenAbortRatio;
    }

    public static bool HasRemovableDivingSuit(Character bot) =>
        ShouldRemoveDivingSuit(bot, targetHull: null, out _);

    public static bool ShouldRemoveDivingSuit(Character bot, Hull? targetHull, out Item? divingSuit)
    {
        divingSuit = bot.Inventory?.FindEquippedItemByTag(Tags.HeavyDivingGear);
        if (divingSuit == null || !divingSuit.IsInteractable(bot))
        {
            return false;
        }

        if (divingSuit.HasTag(Tags.DivingGearWearableIndoors))
        {
            return false;
        }

        if (LoadoutCoordinator.IsWearingLoadoutDivingGear(bot))
        {
            return false;
        }

        if (targetHull != null &&
            bot.AIController is HumanAIController hai &&
            hai.NeedsDivingGear(targetHull, out _))
        {
            return false;
        }

        return true;
    }

    public static bool IsDrySafeHull(Hull? hull, Character bot)
    {
        if (hull == null || hull.IsAirlock || hull.IsWetRoom || hull.WaterPercentage >= 10f)
        {
            return false;
        }

        if (bot.AIController is HumanAIController hai && hai.NeedsDivingGear(hull, out _))
        {
            return false;
        }

        return !LoadoutHelpers.HullHasEnemy(hull, bot);
    }

    public static Hull? FindNearestDrySafeInteriorHull(Character bot, Submarine homeSub)
    {
        if (homeSub == null) { return null; }

        Hull? bestDryWithLocker = null;
        float bestDryWithLockerDistSq = float.MaxValue;
        Hull? bestDry = null;
        float bestDryDistSq = float.MaxValue;
        Hull? fallbackSafe = null;
        float fallbackDistSq = float.MaxValue;

        foreach (Hull hull in Hull.HullList)
        {
            if (hull.Submarine != homeSub) { continue; }
            if (LoadoutHelpers.HullHasEnemy(hull, bot)) { continue; }

            float distSq = Vector2.DistanceSquared(bot.WorldPosition, hull.WorldPosition);

            if (IsDrySafeHull(hull, bot))
            {
                bool hasLocker = HullHasAvailableSuitLocker(hull, bot);
                if (hasLocker && distSq < bestDryWithLockerDistSq)
                {
                    bestDryWithLocker = hull;
                    bestDryWithLockerDistSq = distSq;
                }
                if (distSq < bestDryDistSq)
                {
                    bestDry = hull;
                    bestDryDistSq = distSq;
                }
            }
            else if (distSq < fallbackDistSq)
            {
                fallbackSafe = hull;
                fallbackDistSq = distSq;
            }
        }

        return bestDryWithLocker ?? bestDry ?? fallbackSafe;
    }

    private static bool HullHasAvailableSuitLocker(Hull hull, Character bot)
    {
        foreach (Item item in Item.ItemList)
        {
            if (item.CurrentHull != hull || !item.HasAccess(bot)) { continue; }
            var container = item.GetComponent<ItemContainer>();
            if (container == null || !container.DrawInventory || container.Inventory == null) { continue; }
            if (container.Inventory.EmptySlotCount > 0 && item.HasTag("diving".ToIdentifier()))
            {
                return true;
            }
        }
        return false;
    }

    public static Item? FindDivingSuitLocker(Character bot, Item divingSuit, HashSet<Submarine> allowedSubs)
    {
        Item? bestDryDedicated = null;
        float bestDryDedicatedDistSq = float.MaxValue;
        Item? bestDedicated = null;
        float bestDedicatedDistSq = float.MaxValue;
        Item? bestAny = null;
        float bestAnyDistSq = float.MaxValue;

        foreach (Item item in Item.ItemList)
        {
            if (item.Removed || item.Submarine == null || !allowedSubs.Contains(item.Submarine)) { continue; }
            if (!item.IsInteractable(bot) || !item.HasAccess(bot)) { continue; }
            if (LoadoutHelpers.HullHasEnemy(item.CurrentHull, bot)) { continue; }

            var container = item.GetComponent<ItemContainer>();
            if (container == null || container.Inventory == null) { continue; }
            if (!container.CanBeContained(divingSuit) || !container.Inventory.CanBePut(divingSuit)) { continue; }

            bool isDedicated = item.HasTag("diving".ToIdentifier()) ||
                               item.Prefab.Identifier.Value.Contains("divingsuitlocker", StringComparison.OrdinalIgnoreCase);
            bool isDryHull = IsDrySafeHull(item.CurrentHull, bot);
            float distSq = Vector2.DistanceSquared(bot.WorldPosition, item.WorldPosition);

            if (isDedicated && isDryHull)
            {
                if (distSq < bestDryDedicatedDistSq)
                {
                    bestDryDedicated = item;
                    bestDryDedicatedDistSq = distSq;
                }
            }
            else if (isDedicated)
            {
                if (distSq < bestDedicatedDistSq)
                {
                    bestDedicated = item;
                    bestDedicatedDistSq = distSq;
                }
            }
            else if (distSq < bestAnyDistSq)
            {
                bestAny = item;
                bestAnyDistSq = distSq;
            }
        }

        return bestDryDedicated ?? bestDedicated ?? bestAny;
    }
}
