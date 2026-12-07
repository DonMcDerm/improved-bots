using System;
using System.Collections.Generic;
using System.Linq;
using ImprovedBots.Core.LootCorpses;
using ImprovedBots.Loadout;
using ImprovedBots.Scheduling;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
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
            if (corpse.Submarine.Info.IsOutpost ||
                corpse.Submarine.TeamID == CharacterTeamType.FriendlyNPC)
            {
                return false;
            }
        }

        return corpse.Inventory != null && corpse.IsInventoryAccessibleTo(bot);
    }

    public static float GetCorpseLootReach(Character corpse)
    {
        float colliderExtent = corpse?.AnimController?.Collider != null
            ? ConvertUnits.ToDisplayUnits(corpse.AnimController.Collider.GetMaxExtent())
            : 0f;
        return Math.Max(Character.MaxCharacterInteractionDistance, colliderExtent + 60f);
    }

    public static bool IsWithinCorpseLootReach(Character bot, Character corpse, float reach)
    {
        if (bot == null || corpse == null || bot.Removed || corpse.Removed) { return false; }

        // Prevent a bot inside a hull from trying to loot through a wall or window.
        bool sameSide = (bot.CurrentHull == null && corpse.CurrentHull == null) ||
                        (bot.CurrentHull != null && bot.CurrentHull == corpse.CurrentHull);
        if (!sameSide) { return false; }

        float reachSq = reach * reach;
        if ((Vector2.DistanceSquared(bot.WorldPosition, corpse.WorldPosition) <= reachSq ||
             Vector2.DistanceSquared(bot.WorldPosition, corpse.AnimController.MainLimb.WorldPosition) <= reachSq) &&
            bot.CanSeeTarget(corpse))
        {
            return true;
        }

        var limbs = corpse.AnimController?.Limbs;
        if (limbs == null) { return false; }

        float limbReachSq = Character.MaxCharacterInteractionDistance * Character.MaxCharacterInteractionDistance;
        for (int i = 0; i < limbs.Length; i++)
        {
            var limb = limbs[i];
            if (limb == null || limb.IsSevered || limb.Hidden) { continue; }
            if (Vector2.DistanceSquared(bot.WorldPosition, limb.WorldPosition) <= limbReachSq &&
                (bot.CanSeeTarget(limb) || bot.CanSeeTarget(corpse)))
            {
                return true;
            }
        }

        return false;
    }

    public static ISpatialEntity FindBestApproachEntity(Character bot, Character corpse)
    {
        var limbs = corpse?.AnimController?.Limbs;
        if (bot == null || corpse == null || bot.CurrentHull != null || limbs == null || limbs.Length == 0)
        {
            return corpse!;
        }

        Limb? bestOpenWaterVisible = null;
        float bestOpenWaterVisibleDistSq = float.MaxValue;
        Limb? bestOpenWater = null;
        float bestOpenWaterDistSq = float.MaxValue;
        Limb? bestVisible = null;
        float bestVisibleDistSq = float.MaxValue;
        Limb? bestAny = null;
        float bestAnyDistSq = float.MaxValue;

        for (int i = 0; i < limbs.Length; i++)
        {
            var limb = limbs[i];
            if (limb == null || limb.IsSevered || limb.Hidden) { continue; }

            float distSq = Vector2.DistanceSquared(bot.WorldPosition, limb.WorldPosition);
            bool inOpenWater = Hull.FindHull(limb.WorldPosition, useWorldCoordinates: true) == null;
            bool visible = bot.CanSeeTarget(limb);

            if (inOpenWater && visible && distSq < bestOpenWaterVisibleDistSq)
            {
                bestOpenWaterVisible = limb;
                bestOpenWaterVisibleDistSq = distSq;
            }
            else if (inOpenWater && distSq < bestOpenWaterDistSq)
            {
                bestOpenWater = limb;
                bestOpenWaterDistSq = distSq;
            }
            else if (visible && distSq < bestVisibleDistSq)
            {
                bestVisible = limb;
                bestVisibleDistSq = distSq;
            }
            else if (distSq < bestAnyDistSq)
            {
                bestAny = limb;
                bestAnyDistSq = distSq;
            }
        }

        return (ISpatialEntity?)(bestOpenWaterVisible ?? bestOpenWater ?? bestVisible ?? bestAny) ?? corpse;
    }

    public static bool HasAnyOutsideEligibleCorpse(
        Character bot,
        HashSet<Submarine> allowedSubs,
        WorldBounds subBounds,
        float rangeDisplay,
        double now)
    {
        var snapshots = GatherCorpseSnapshots(bot, allowedSubs, out var corpseById);
        for (int i = 0; i < snapshots.Count; i++)
        {
            var s = snapshots[i];
            if (!CorpseTargetSelector.IsEligible(in s, subBounds, rangeDisplay, bot.ID, LootCorpsesCoordinator.Reservations, skippedIds: null, now))
            {
                continue;
            }

            if (corpseById.TryGetValue(s.CharacterId, out var corpse) &&
                (corpse.CurrentHull == null || corpse.Submarine == null || !allowedSubs.Contains(corpse.Submarine)))
            {
                return true;
            }
        }

        return false;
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

        return bestDry ?? fallbackSafe;
    }

    public static bool IsSafeToStowSuitHull(Hull? hull, Character bot)
    {
        if (hull == null || hull.LethalPressure > 0f || hull.WaterPercentage >= 50f || hull.FireCount > 0)
        {
            return false;
        }

        if (bot.AIController is HumanAIController hai && hai.NeedsDivingGear(hull, out _))
        {
            return false;
        }

        return !LoadoutHelpers.HullHasEnemy(hull, bot);
    }

    public static Item? FindDivingSuitLocker(Character bot, Item divingSuit, HashSet<Submarine> allowedSubs)
    {
        Item? bestDedicated = null;
        float bestDedicatedDistSq = float.MaxValue;
        Item? bestAny = null;
        float bestAnyDistSq = float.MaxValue;

        foreach (Item item in Item.ItemList)
        {
            if (item.Removed || item.Submarine == null || !allowedSubs.Contains(item.Submarine)) { continue; }
            if (!item.IsInteractable(bot) || !item.HasAccess(bot)) { continue; }
            if (!IsSafeToStowSuitHull(item.CurrentHull, bot)) { continue; }

            var container = item.GetComponent<ItemContainer>();
            if (container == null || container.Inventory == null) { continue; }
            if (!container.CanBeContained(divingSuit) || !container.Inventory.CanBePut(divingSuit)) { continue; }

            bool isDedicated = item.HasTag("diving".ToIdentifier()) ||
                               item.Prefab.Identifier.Value.Contains("divingsuitlocker", StringComparison.OrdinalIgnoreCase);
            float distSq = Vector2.DistanceSquared(bot.WorldPosition, item.WorldPosition);

            if (isDedicated)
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

        return bestDedicated ?? bestAny;
    }

    public static bool BotHasScooter(Character? bot)
    {
        if (bot?.Inventory == null) { return false; }
        return bot.Inventory.FindItem(static i => i != null && !i.Removed && i.HasTag(Tags.Scooter), recursive: true) != null;
    }

    public static float GetScooterBestBatteryPercent(Item? scooter)
    {
        if (scooter?.OwnInventory == null) { return 0f; }

        float best = 0f;
        foreach (Item contained in scooter.OwnInventory.AllItems)
        {
            if (contained != null &&
                !contained.Removed &&
                contained.HasTag(Tags.MobileBattery) &&
                contained.Condition > 0f &&
                contained.ConditionPercentage > best)
            {
                best = contained.ConditionPercentage;
            }
        }
        return best;
    }

    public static bool ScooterProvidesCargoSlots(Item? scooter)
    {
        if (scooter == null || scooter.Removed) { return false; }
        var container = scooter.GetComponent<ItemContainer>();
        if (container == null || !container.DrawInventory || !container.AllowDragAndDrop || container.AutoInject)
        {
            return false;
        }

        int batterySubSlot = container.HasSubContainers
            ? (container.FindSuitableSubContainerIndex(Tags.MobileBattery) ?? -1)
            : -1;

        for (int i = 0; i < container.Capacity; i++)
        {
            if (i != batterySubSlot && !IsBatteryOnlySlot(container, i))
            {
                return true;
            }
        }
        return false;
    }

    public static Item? FindScooterToGrab(
        Character bot,
        Submarine? homeSub,
        HashSet<Submarine> allowedSubs,
        WorldBounds bounds,
        double now)
    {
        if (!LootCorpsesSettings.UseDivingScooter || BotHasScooter(bot))
        {
            return null;
        }

        if (homeSub == null || bot.CurrentHull == null || bot.Submarine == null || !allowedSubs.Contains(bot.Submarine))
        {
            return null;
        }

        if (!HasAnyOutsideEligibleCorpse(bot, allowedSubs, bounds, LootCorpsesSettings.RangeDisplayUnits, now))
        {
            return null;
        }

        LoadoutCoordinator.Reservations.PruneExpired(now);
        return FindBestAvailableScooter(bot, allowedSubs, now);
    }

    public static Item? FindBestAvailableScooter(Character bot, HashSet<Submarine> allowedSubs, double now)
    {
        if (bot == null || bot.Removed || allowedSubs.Count == 0) { return null; }

        if (ItemIndex.Version == 0)
        {
            ItemIndex.Rebuild();
        }

        var indexed = ItemIndex.FindByTag(Tags.Scooter);
        if (indexed.Count == 0)
        {
            ItemIndex.Rebuild();
            indexed = ItemIndex.FindByTag(Tags.Scooter);
        }

        if (indexed.Count == 0) { return null; }

        var botSlots = BuildBotSlotSnapshots(bot, Array.Empty<Item>(), out _);
        int emptyLootSlots = 0;
        for (int i = 0; i < botSlots.Count; i++)
        {
            if (botSlots[i].ExistingCount == 0)
            {
                emptyLootSlots++;
            }
        }

        var snapshots = new List<ScooterCandidateSnapshot>(indexed.Count);
        var byId = new Dictionary<ushort, Item>(indexed.Count);

        for (int i = 0; i < indexed.Count; i++)
        {
            var entry = indexed[i];
            var item = entry.Item;
            if (!LoadoutHelpers.IsAllowedSource(item, bot, allowedSubs)) { continue; }
            if (LoadoutHelpers.IsHullHazardous(entry.Hull, bot) || LoadoutHelpers.HullHasEnemy(entry.Hull, bot)) { continue; }

            float batteryPercent = GetScooterBestBatteryPercent(item);
            bool reservedByOther = LoadoutCoordinator.Reservations.IsReservedByOther(item.ID, bot.ID, now);

            byId[item.ID] = item;
            snapshots.Add(new ScooterCandidateSnapshot(
                item.ID,
                entry.WorldPosition.X,
                entry.WorldPosition.Y,
                batteryPercent,
                entry.Quality,
                FitsInAnySlot: !IsUnstorableOrBulky(item),
                ProvidesCargoSlots: ScooterProvidesCargoSlots(item),
                IsReservedByOther: reservedByOther));
        }

        var chosen = ScooterSelector.SelectBest(snapshots, bot.WorldPosition.X, bot.WorldPosition.Y, emptyLootSlots);
        return chosen.HasValue && byId.TryGetValue(chosen.Value.ItemId, out var scooter) ? scooter : null;
    }

    public static ItemContainer? FindFallbackScooterContainer(
        Character bot,
        Item scooter,
        Hull? preferredHull,
        HashSet<Submarine> allowedSubs)
    {
        if (bot == null || scooter == null || scooter.Removed) { return null; }

        ItemContainer? best = null;
        float bestDistSq = float.MaxValue;

        foreach (Item item in Item.ItemList)
        {
            if (item == null || item.Removed || item.Submarine == null || !allowedSubs.Contains(item.Submarine)) { continue; }
            if (preferredHull != null && item.CurrentHull != preferredHull) { continue; }
            if (!item.IsInteractable(bot) || !item.HasAccess(bot) || item.HasTag(Tags.DontTakeItems)) { continue; }
            if (item.HasTag(Tags.DivingGear) || item.HasTag(Tags.HeavyDivingGear)) { continue; }
            if (LoadoutHelpers.HullHasEnemy(item.CurrentHull, bot)) { continue; }

            var container = item.GetComponent<ItemContainer>();
            if (container?.Inventory == null ||
                !container.CanBeContained(scooter) ||
                !container.Inventory.CanBePut(scooter))
            {
                continue;
            }

            float distSq = Vector2.DistanceSquared(bot.WorldPosition, item.WorldPosition);
            if (distSq < bestDistSq)
            {
                best = container;
                bestDistSq = distSq;
            }
        }

        return best;
    }
}
