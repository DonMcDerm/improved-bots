using System;
using System.Collections.Generic;
using System.Linq;
using ImprovedBots.Core.AutoDeconstruct;
using ImprovedBots.Scheduling;
using Barotrauma;
using Barotrauma.Items.Components;

namespace ImprovedBots.AutoDeconstruct;

/// <summary>
/// Periodically scans for empty ammo boxes and empty item delivery crates aboard the crew's submarine
/// and assigns idle bots to deconstruct them when enabled in settings.
/// </summary>
public static class AutoDeconstructCoordinator
{
    public static readonly Identifier AmmoBoxTag = "ammobox".ToIdentifier();

    private static readonly object StateLock = new();
    private static readonly Dictionary<ushort, AutoDeconstructObjective> ActiveObjectivesByBotId = new();
    private static readonly Dictionary<ushort, ushort> ClaimedItemToBot = new();
    private static readonly HashSet<ushort> AutoMarkedItemIds = new();
    private static readonly Dictionary<ushort, double> CooldownUntilByItemId = new();

    private static IDisposable? _scheduledTask;
    private static bool _initialized;

    public static void Init()
    {
        if (_initialized) { return; }
        _initialized = true;

        _scheduledTask = UpdateScheduler.Register(new ScheduledTask
        {
            Id = "AutoDeconstructCoordinator",
            Interval = AutoDeconstructConfig.ScanIntervalSeconds,
            Scope = TaskScope.InRound | TaskScope.Authority,
            Run = _ => Tick()
        });

        Plugin.HookService.RegisterHook<PluginRoundEndedDelegate>(OnRoundEnded);
    }

    public static void Dispose()
    {
        if (!_initialized) { return; }
        _initialized = false;

        _scheduledTask?.Dispose();
        _scheduledTask = null;

        try
        {
            Plugin.HookService.DeregisterHook<PluginRoundEndedDelegate>(OnRoundEnded);
        }
        catch
        {
            // Ignore during shutdown.
        }

        ClearAll();
    }

    /// <summary>
    /// Returns true if <paramref name="item"/> still matches at least one enabled auto-deconstruct rule
    /// and is in a valid state to be deconstructed.
    /// </summary>
    public static bool IsItemStillEligible(Item item, Character? actingBot = null)
    {
        if (item == null || item.Removed || item.Submarine == null) { return false; }

        var allowedSubs = GetAllowedSubs();
        if (allowedSubs.Count == 0 || !allowedSubs.Contains(item.Submarine)) { return false; }

        return MatchesEnabledCategory(item, out _) && IsCommonDeconstructEligible(item, actingBot);
    }

    private static void OnRoundEnded(GameSession _)
    {
        ClearAll();
    }

    private static void ClearAll()
    {
        lock (StateLock)
        {
            UnmarkAllAutoMarkedItemsLocked();

            foreach (var obj in ActiveObjectivesByBotId.Values)
            {
                obj.Abandon = true;
            }

            ActiveObjectivesByBotId.Clear();
            ClaimedItemToBot.Clear();
            CooldownUntilByItemId.Clear();
        }
    }

    private static void Tick()
    {
#if CLIENT
        if (!GameMain.IsSingleplayer) { return; }
#endif

        if (Level.Loaded == null || Submarine.MainSub == null)
        {
            ClearAll();
            return;
        }

        bool deconstructAmmo = AutoDeconstructSettings.DeconstructEmptyAmmoBoxes;
        bool deconstructCrates = AutoDeconstructSettings.DeconstructDeliveryCrates;

        lock (StateLock)
        {
            PruneStateLocked();

            if (!deconstructAmmo && !deconstructCrates)
            {
                UnmarkAllAutoMarkedItemsLocked();
                CancelAllActiveObjectivesLocked();
                return;
            }

            var allowedSubs = GetAllowedSubs();
            if (allowedSubs.Count == 0) { return; }

            var candidates = CollectEligibleItems(allowedSubs, deconstructAmmo, deconstructCrates);

            // Unmark any item we previously marked that is no longer eligible (e.g. refilled, filled, or setting disabled).
            if (AutoMarkedItemIds.Count > 0)
            {
                var candidateIds = new HashSet<ushort>(candidates.Count);
                for (int i = 0; i < candidates.Count; i++)
                {
                    candidateIds.Add(candidates[i].ID);
                }

                var toUnmark = new List<ushort>();
                foreach (ushort id in AutoMarkedItemIds)
                {
                    if (!candidateIds.Contains(id))
                    {
                        toUnmark.Add(id);
                    }
                }

                for (int i = 0; i < toUnmark.Count; i++)
                {
                    ushort id = toUnmark[i];
                    AutoMarkedItemIds.Remove(id);
                    if (Entity.FindEntityByID(id) is Item item && !item.Removed)
                    {
                        Item.DeconstructItems.Remove(item);
                    }
                }
            }

            if (candidates.Count == 0) { return; }

            // Mark eligible items so vanilla cleanup/deconstruct orders handle them (and won't put them back on shelves).
            for (int i = 0; i < candidates.Count; i++)
            {
                var item = candidates[i];
                if (Item.DeconstructItems.Add(item))
                {
                    AutoMarkedItemIds.Add(item.ID);
                }
            }

            // Delivery crates are only auto-marked for vanilla cleanup/deconstruct orders to handle.
            if (!deconstructAmmo) { return; }

            var deconstructors = FindOnboardDeconstructors(allowedSubs);
            if (deconstructors.Count == 0) { return; }

            double now = Timing.TotalTimeUnpaused;

            for (int i = 0; i < candidates.Count; i++)
            {
                var item = candidates[i];
                if (!IsEmptyAmmoBox(item)) { continue; }
                if (ClaimedItemToBot.ContainsKey(item.ID)) { continue; }
                if (CooldownUntilByItemId.TryGetValue(item.ID, out double until) && now < until) { continue; }
                if (IsClaimedByOtherDeconstructObjective(item)) { continue; }

                var bot = FindAvailableIdleBot(allowedSubs, deconstructors, item);
                if (bot == null) { break; }

                AssignBotToItemLocked(bot, item);
            }
        }
    }

    private static void PruneStateLocked()
    {
        double now = Timing.TotalTimeUnpaused;

        if (CooldownUntilByItemId.Count > 0)
        {
            var expired = new List<ushort>();
            foreach (var kvp in CooldownUntilByItemId)
            {
                if (now >= kvp.Value || Entity.FindEntityByID(kvp.Key) is not Item it || it.Removed)
                {
                    expired.Add(kvp.Key);
                }
            }
            for (int i = 0; i < expired.Count; i++)
            {
                CooldownUntilByItemId.Remove(expired[i]);
            }
        }

        if (AutoMarkedItemIds.Count > 0)
        {
            var deadIds = new List<ushort>();
            foreach (ushort id in AutoMarkedItemIds)
            {
                if (Entity.FindEntityByID(id) is not Item it || it.Removed)
                {
                    deadIds.Add(id);
                }
            }
            for (int i = 0; i < deadIds.Count; i++)
            {
                AutoMarkedItemIds.Remove(deadIds[i]);
            }
        }

        if (ActiveObjectivesByBotId.Count > 0)
        {
            var allowedSubs = GetAllowedSubs();
            var toRemove = new List<ushort>();

            foreach (var kvp in ActiveObjectivesByBotId)
            {
                ushort botId = kvp.Key;
                var obj = kvp.Value;
                var bot = Entity.FindEntityByID(botId) as Character;

                if (bot == null ||
                    bot.Removed ||
                    bot.IsDead ||
                    bot.IsIncapacitated ||
                    !bot.IsBot ||
                    bot.Submarine == null ||
                    !allowedSubs.Contains(bot.Submarine) ||
                    obj.IsCompleted ||
                    obj.Abandon ||
                    obj.TargetItem.Removed)
                {
                    obj.Abandon = true;
                    toRemove.Add(botId);
                }
            }

            for (int i = 0; i < toRemove.Count; i++)
            {
                ushort botId = toRemove[i];
                if (ActiveObjectivesByBotId.TryGetValue(botId, out var obj))
                {
                    ClaimedItemToBot.Remove(obj.TargetItem.ID);
                    ActiveObjectivesByBotId.Remove(botId);
                }
            }
        }
    }

    private static void UnmarkAllAutoMarkedItemsLocked()
    {
        if (AutoMarkedItemIds.Count == 0) { return; }

        foreach (ushort id in AutoMarkedItemIds)
        {
            if (Entity.FindEntityByID(id) is Item item && !item.Removed)
            {
                Item.DeconstructItems.Remove(item);
            }
        }
        AutoMarkedItemIds.Clear();
    }

    private static void CancelAllActiveObjectivesLocked()
    {
        if (ActiveObjectivesByBotId.Count == 0) { return; }

        foreach (var obj in ActiveObjectivesByBotId.Values)
        {
            obj.Abandon = true;
        }
        ActiveObjectivesByBotId.Clear();
        ClaimedItemToBot.Clear();
    }

    private static HashSet<Submarine> GetAllowedSubs()
    {
        var result = new HashSet<Submarine>();
        var mainSub = Submarine.MainSub;
        if (mainSub == null) { return result; }

        result.Add(mainSub);
        foreach (var connected in mainSub.GetConnectedSubs())
        {
            if (connected != null && connected.TeamID == mainSub.TeamID)
            {
                result.Add(connected);
            }
        }
        return result;
    }

    private static List<Item> CollectEligibleItems(
        HashSet<Submarine> allowedSubs,
        bool deconstructAmmo,
        bool deconstructCrates)
    {
        var results = new List<Item>();
        var seenIds = new HashSet<ushort>();

        if (deconstructAmmo)
        {
            var ammoBoxes = ItemIndex.FindByTag(AmmoBoxTag);
            for (int i = 0; i < ammoBoxes.Count; i++)
            {
                var indexed = ammoBoxes[i];
                if (!allowedSubs.Contains(indexed.Submarine)) { continue; }
                var item = indexed.Item;
                if (!seenIds.Add(item.ID)) { continue; }
                if (IsEmptyAmmoBox(item) && IsCommonDeconstructEligible(item))
                {
                    results.Add(item);
                }
            }
        }

        if (deconstructCrates)
        {
            var crates = ItemIndex.FindByTag(Tags.Crate);
            for (int i = 0; i < crates.Count; i++)
            {
                var indexed = crates[i];
                if (!allowedSubs.Contains(indexed.Submarine)) { continue; }
                var item = indexed.Item;
                if (!seenIds.Add(item.ID)) { continue; }
                if (IsEmptyDeliveryCrate(item) && IsCommonDeconstructEligible(item))
                {
                    results.Add(item);
                }
            }
        }

        return results;
    }

    private static bool MatchesEnabledCategory(Item item, out bool isAmmo)
    {
        if (AutoDeconstructSettings.DeconstructEmptyAmmoBoxes && IsEmptyAmmoBox(item))
        {
            isAmmo = true;
            return true;
        }

        if (AutoDeconstructSettings.DeconstructDeliveryCrates && IsEmptyDeliveryCrate(item))
        {
            isAmmo = false;
            return true;
        }

        isAmmo = false;
        return false;
    }

    private static bool IsEmptyAmmoBox(Item item) =>
        item.HasTag(AmmoBoxTag) && item.Condition <= 0f;

    private static bool IsEmptyDeliveryCrate(Item item) =>
        item.HasTag(Tags.Crate) &&
        item.HasTag(Tags.AllowCleanup) &&
        !item.HasTag(Tags.CargoMissionItem) &&
        (item.OwnInventory == null || item.OwnInventory.IsEmpty());

    private static bool IsCommonDeconstructEligible(Item item, Character? actingBot = null)
    {
        if (item.Removed || !item.AllowDeconstruct) { return false; }
        if (item.OrderedToBeIgnored || item.NonInteractable || item.NonPlayerTeamInteractable || item.IsHidden) { return false; }

        if (item.Prefab.DeconstructItems.Any() &&
            item.Prefab.DeconstructItems.All(d => d.RequiredOtherItem.Length > 0))
        {
            return false;
        }

        // Do not target items already sitting inside a deconstructor or fabricator.
        if (item.Container != null &&
            (item.Container.GetComponent<Deconstructor>() != null ||
             item.Container.GetComponent<Fabricator>() != null))
        {
            return false;
        }

        // Do not take items out of a player's or another character's inventory.
        if (item.GetRootInventoryOwner() is Character owner && owner != actingBot)
        {
            return false;
        }

        if (item.CurrentHull != null && item.CurrentHull.FireSources.Count > 0)
        {
            return false;
        }

        return true;
    }

    private static List<Deconstructor> FindOnboardDeconstructors(HashSet<Submarine> allowedSubs)
    {
        var list = new List<Deconstructor>();
        var items = Item.ItemList;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item == null || item.Removed || item.Submarine == null) { continue; }
            if (!allowedSubs.Contains(item.Submarine)) { continue; }

            var decon = item.GetComponent<Deconstructor>();
            if (decon?.InputContainer == null) { continue; }
            if (item.NonInteractable || item.NonPlayerTeamInteractable) { continue; }

            list.Add(decon);
        }
        return list;
    }

    private static bool IsClaimedByOtherDeconstructObjective(Item item)
    {
        foreach (var c in Character.CharacterList)
        {
            if (c == null || c.Removed || !HumanAIController.IsActive(c)) { continue; }
            if (c.AIController is HumanAIController hai &&
                hai.ObjectiveManager.CurrentObjective is AIObjectiveDeconstructItem decon &&
                decon.Item == item)
            {
                return true;
            }
        }
        return false;
    }

    private static Character? FindAvailableIdleBot(
        HashSet<Submarine> allowedSubs,
        List<Deconstructor> deconstructors,
        Item item)
    {
        var teamId = Submarine.MainSub?.TeamID ?? CharacterTeamType.Team1;

        foreach (var c in Character.CharacterList)
        {
            if (c == null || c.Removed || c.IsDead || c.IsIncapacitated || !c.IsBot) { continue; }
            if (c.TeamID != teamId) { continue; }
            if (c.Submarine == null || !allowedSubs.Contains(c.Submarine)) { continue; }
            if (item.IgnoreByAI(c)) { continue; }
            if (ActiveObjectivesByBotId.ContainsKey(c.ID)) { continue; }
            if (c.AIController is not HumanAIController hai) { continue; }

            if (hai.ObjectiveManager.CurrentOrder != null) { continue; }
            var currentObj = hai.ObjectiveManager.CurrentObjective;
            if (currentObj != null && currentObj is not AIObjectiveIdle) { continue; }

            if (hai.ObjectiveManager.Objectives.OfType<AutoDeconstructObjective>().Any()) { continue; }

            // Ensure at least one deconstructor is accessible to this bot and can accept this item.
            bool hasAccessibleDecon = false;
            for (int i = 0; i < deconstructors.Count; i++)
            {
                var decon = deconstructors[i];
                if (decon.Item.IgnoreByAI(c) || !decon.Item.HasAccess(c)) { continue; }
                if (!decon.InputContainer.Inventory.CanBePut(item)) { continue; }
                if (item.Prefab.DeconstructItems.Any() &&
                    !item.Prefab.DeconstructItems.Any(it => it.IsValidDeconstructor(decon.Item)))
                {
                    continue;
                }
                hasAccessibleDecon = true;
                break;
            }

            if (!hasAccessibleDecon) { continue; }

            return c;
        }

        return null;
    }

    private static void AssignBotToItemLocked(Character bot, Item item)
    {
        if (bot.AIController is not HumanAIController hai) { return; }

        ushort botId = bot.ID;
        var obj = new AutoDeconstructObjective(
            item,
            bot,
            hai.ObjectiveManager,
            onFinished: (itemId, completed) => OnObjectiveFinished(botId, itemId, completed));

        ActiveObjectivesByBotId[botId] = obj;
        ClaimedItemToBot[item.ID] = botId;

        hai.ObjectiveManager.AddObjective(obj);
        hai.ObjectiveManager.SortObjectives();
    }

    private static void OnObjectiveFinished(ushort botId, ushort itemId, bool completed)
    {
        lock (StateLock)
        {
            ActiveObjectivesByBotId.Remove(botId);
            ClaimedItemToBot.Remove(itemId);

            if (!completed)
            {
                CooldownUntilByItemId[itemId] = Timing.TotalTimeUnpaused + AutoDeconstructConfig.FailureCooldownSeconds;
            }
        }
    }
}
