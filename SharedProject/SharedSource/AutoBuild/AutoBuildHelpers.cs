using System;
using System.Collections.Generic;
using System.Linq;
using ImprovedBots.Core.AutoBuild;
using ImprovedBots.Loadout;
using Barotrauma;
using Barotrauma.Abilities;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace ImprovedBots.AutoBuild;

/// <summary>
/// Barotrauma adapters for Auto-build: prefab eligibility, recipe filtering, quality/talent scoring,
/// storage/equipped counting, machine discovery, and cached 0.5 s turret threat detection.
/// </summary>
public static class AutoBuildHelpers
{
    public readonly record struct PrefabCapabilities(
        bool IsEligibleForPicker,
        bool IsCraftable,
        bool CanNormalDeconstruct,
        bool SupportsQuality,
        int DefaultBatchAmount);

    private static readonly object CacheLock = new();
    private static readonly Dictionary<Identifier, PrefabCapabilities> PrefabCache = new();

    private static readonly object ThreatLock = new();
    private static readonly Dictionary<ushort, bool> TurretThreatenedByItemId = new();
    private static bool _anyEnemiesAboard;

    public static bool AnyEnemiesAboard
    {
        get
        {
            lock (ThreatLock)
            {
                return _anyEnemiesAboard;
            }
        }
    }

    public static void ClearCaches()
    {
        lock (CacheLock)
        {
            PrefabCache.Clear();
        }
        lock (ThreatLock)
        {
            TurretThreatenedByItemId.Clear();
            _anyEnemiesAboard = false;
        }
    }

    public static PrefabCapabilities GetPrefabCapabilities(ItemPrefab? prefab)
    {
        if (prefab == null || prefab.Identifier.IsEmpty)
        {
            return default;
        }

        lock (CacheLock)
        {
            if (PrefabCache.TryGetValue(prefab.Identifier, out var cached))
            {
                return cached;
            }
        }

        bool isPickable = LoadoutHelpers.IsPickableNonIdCardPrefab(prefab) &&
                          !AutoBuildEntry.IsForbiddenPrefabId(prefab.Identifier.Value);

        bool isCraftable = false;
        int defaultBatch = 1;
        foreach (var recipe in prefab.FabricationRecipes.Values)
        {
            if (recipe == null || recipe.RequiredMoney > 0 || recipe.HideForNonTraitors) { continue; }
            isCraftable = true;
            defaultBatch = Math.Max(1, recipe.Amount);
            break;
        }

        bool canNormalDeconstruct = prefab.DeconstructItems.Any(d =>
            d.RequiredOtherItem.Length == 0);

        bool supportsQuality = prefab.ConfigElement?.GetChildElement("Quality") != null;
        bool eligible = isPickable && (isCraftable || canNormalDeconstruct);

        var computed = new PrefabCapabilities(
            eligible,
            isCraftable,
            canNormalDeconstruct,
            supportsQuality,
            defaultBatch);

        lock (CacheLock)
        {
            PrefabCache[prefab.Identifier] = computed;
        }
        return computed;
    }

    public static bool IsEligibleForPicker(ItemPrefab? prefab) => GetPrefabCapabilities(prefab).IsEligibleForPicker;
    public static bool IsCraftablePrefab(ItemPrefab? prefab) => GetPrefabCapabilities(prefab).IsCraftable;
    public static bool CanNormalDeconstruct(ItemPrefab? prefab) => GetPrefabCapabilities(prefab).CanNormalDeconstruct;
    public static bool SupportsQuality(ItemPrefab? prefab) => GetPrefabCapabilities(prefab).SupportsQuality;

    public static List<FabricationRecipe> GetEligibleRecipes(ItemPrefab? prefab)
    {
        var list = new List<FabricationRecipe>();
        if (prefab == null) { return list; }

        foreach (var recipe in prefab.FabricationRecipes.Values)
        {
            if (recipe == null || recipe.RequiredMoney > 0 || recipe.HideForNonTraitors) { continue; }
            list.Add(recipe);
        }

        return list;
    }

    public static FabricationRecipe? FindRecipeByHash(ItemPrefab? prefab, uint recipeHash)
    {
        if (prefab == null) { return null; }
        if (recipeHash != 0 && prefab.FabricationRecipes.TryGetValue(recipeHash, out var exact) &&
            exact != null && exact.RequiredMoney <= 0 && !exact.HideForNonTraitors)
        {
            return exact;
        }

        foreach (var recipe in prefab.FabricationRecipes.Values)
        {
            if (recipe != null && recipe.RequiredMoney <= 0 && !recipe.HideForNonTraitors)
            {
                return recipe;
            }
        }

        return null;
    }

    public static string FormatRecipeIngredientsSummary(FabricationRecipe? recipe)
    {
        if (recipe == null || recipe.RequiredItems.IsDefaultOrEmpty) { return string.Empty; }

        var parts = new List<string>(recipe.RequiredItems.Length);
        foreach (var req in recipe.RequiredItems)
        {
            string name = req.FirstMatchingPrefab?.Name.Value
                ?? req.ItemPrefabs.FirstOrDefault()?.Name.Value
                ?? "?";

            if (req.MaxCondition < 1f)
            {
                int maxPct = (int)Math.Round(req.MaxCondition * 100f);
                name = maxPct <= 10 ? $"{name} (≤{maxPct}%)" : $"{name} (<={maxPct}%)";
            }

            if (req.Amount > 1)
            {
                name = $"{name} ×{req.Amount}";
            }

            parts.Add(name);
        }

        return string.Join(", ", parts);
    }

    public static FabricationRecipe? FindRecipeForFabricator(
        ItemPrefab prefab,
        Fabricator fabricator,
        Character? checker,
        out bool recipeLocked,
        uint preferredRecipeHash = 0)
    {
        recipeLocked = false;
        if (prefab == null || fabricator == null) { return null; }

        var recipes = FabricatorAccess.GetRecipes(fabricator);
        FabricationRecipe? lockedCandidate = null;

        if (preferredRecipeHash != 0)
        {
            if (recipes.TryGetValue(preferredRecipeHash, out var exact) &&
                exact != null &&
                exact.TargetItem == prefab &&
                exact.RequiredMoney <= 0 &&
                !exact.HideForNonTraitors &&
                !FabricatorAccess.IsLimitExhausted(fabricator, exact.RecipeHash))
            {
                if (checker != null && fabricator.MissingRequiredRecipe(exact, checker))
                {
                    recipeLocked = true;
                    return null;
                }
                return exact;
            }

            return null;
        }

        foreach (var recipe in recipes.Values)
        {
            if (recipe == null || recipe.TargetItem != prefab) { continue; }
            if (recipe.RequiredMoney > 0 || recipe.HideForNonTraitors) { continue; }
            if (FabricatorAccess.IsLimitExhausted(fabricator, recipe.RecipeHash)) { continue; }

            if (checker != null && fabricator.MissingRequiredRecipe(recipe, checker))
            {
                lockedCandidate ??= recipe;
                continue;
            }

            return recipe;
        }

        if (lockedCandidate != null)
        {
            recipeLocked = true;
        }
        return null;
    }

    public static QualityDistribution ComputeQualityDistribution(FabricationRecipe recipe, Character bot)
    {
        if (recipe?.TargetItem == null || bot?.Info == null)
        {
            return QualityDistribution.None;
        }

        bool supportsQuality = recipe.TargetItem.ConfigElement?.GetChildElement("Quality") != null;
        if (!supportsQuality)
        {
            return QualityDistribution.None;
        }

        float floatQuality = bot.GetStatValue(StatTypes.IncreaseFabricationQuality, includeSaved: false);
        foreach (var tag in recipe.TargetItem.Tags)
        {
            floatQuality += bot.Info.GetSavedStatValue(StatTypes.IncreaseFabricationQuality, tag);
        }
        if (!recipe.TargetItem.Tags.Contains(recipe.TargetItem.Identifier))
        {
            floatQuality += bot.Info.GetSavedStatValue(StatTypes.IncreaseFabricationQuality, recipe.TargetItem.Identifier);
        }

        var skills = new List<QualitySkillRequirement>(recipe.RequiredSkills.Length);
        foreach (var skill in recipe.RequiredSkills)
        {
            skills.Add(new QualitySkillRequirement(
                skill.Identifier.Value,
                skill.Level,
                bot.GetSkillLevel(skill.Identifier)));
        }

        return QualityCalculator.Calculate(new QualityCalcInput(
            SupportsQuality: true,
            MaxStackSize: recipe.TargetItem.MaxStackSize,
            FixedRecipeQuality: recipe.Quality,
            StatQualityBonus: floatQuality,
            Skills: skills));
    }

    public static int EstimateFabricationOutputAmount(FabricationRecipe recipe, Character bot)
    {
        if (recipe == null || bot == null) { return 1; }
        int amount = Math.Max(1, recipe.Amount);
        int bonus = 0;

        foreach (var talent in bot.CharacterTalents)
        {
            var el = talent.Prefab?.ConfigElement;
            if (el == null) { continue; }
            string raw = el.ToString();
            if (raw.Contains("OnItemFabricatedAmount", StringComparison.OrdinalIgnoreCase))
            {
                bonus++;
            }
        }

        foreach (var crew in Character.GetFriendlyCrew(bot))
        {
            if (crew == null || crew.Removed) { continue; }
            foreach (var talent in crew.CharacterTalents)
            {
                var el = talent.Prefab?.ConfigElement;
                if (el == null) { continue; }
                string raw = el.ToString();
                if (raw.Contains("OnAllyItemFabricatedAmount", StringComparison.OrdinalIgnoreCase))
                {
                    bonus++;
                }
            }
        }

        return amount + bonus;
    }

    public static float ComputeDeconstructorBonusScore(ItemPrefab prefab, Character bot)
    {
        if (bot == null || bot.Removed || prefab == null) { return 0f; }

        float score = 0f;
        foreach (var talent in bot.CharacterTalents)
        {
            var el = talent.Prefab?.ConfigElement;
            if (el == null) { continue; }
            string raw = el.ToString();
            if (raw.Contains("OnItemDeconstructedMaterial", StringComparison.OrdinalIgnoreCase))
            {
                score += 1f;
            }
            else if (raw.Contains("OnItemDeconstructed", StringComparison.OrdinalIgnoreCase))
            {
                score += 0.25f;
            }
        }

        return score;
    }

    public static int ComputeBotCapabilitySignature(Character bot, FabricationRecipe recipe)
    {
        if (bot?.Info == null || recipe == null) { return 0; }
        var hc = new HashCode();
        hc.Add(bot.ID);
        hc.Add(bot.Info.UnlockedTalents.Count);
        foreach (var skill in recipe.RequiredSkills)
        {
            hc.Add(skill.Identifier);
            hc.Add((int)Math.Round(bot.GetSkillLevel(skill.Identifier)));
        }
        hc.Add((int)Math.Round(bot.GetStatValue(StatTypes.IncreaseFabricationQuality, includeSaved: false) * 100f));
        return hc.ToHashCode();
    }

    public static HashSet<Submarine> GetAllowedSubmarines(CharacterTeamType team = CharacterTeamType.Team1)
    {
        var result = new HashSet<Submarine>();
        Submarine? root = null;

        if (Submarine.MainSub != null &&
            !Submarine.MainSub.Info.IsOutpost &&
            Submarine.MainSub.TeamID == team)
        {
            root = Submarine.MainSub;
        }
        else if (Submarine.MainSubs != null)
        {
            root = Submarine.MainSubs.FirstOrDefault(s =>
                s != null && !s.Info.IsOutpost && s.Info.IsPlayer && s.TeamID == team);
        }

        if (root == null) { return result; }

        result.Add(root);
        foreach (var connected in root.GetConnectedSubs())
        {
            if (connected != null &&
                !connected.Info.IsOutpost &&
                connected.Info.IsPlayer &&
                connected.TeamID == team)
            {
                result.Add(connected);
            }
        }

        return result;
    }

    /// <summary>
    /// Returns the player's own submarines plus any currently docked, peaceful friendly NPC outposts
    /// whose fabricators, medical fabricators, and deconstructors bots may safely walk to and use.
    /// Never includes abandoned/hostile outposts, pirate stations, wrecks, or stations with active combat/hostiles.
    /// </summary>
    public static HashSet<Submarine> GetMachineSubmarines(HashSet<Submarine> allowedSubs, CharacterTeamType team = CharacterTeamType.Team1)
    {
        var result = new HashSet<Submarine>(allowedSubs);
        if (allowedSubs.Count == 0) { return result; }

        Character? referenceBot = null;
        var chars = Character.CharacterList;
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (c != null && !c.Removed && !c.IsDead && c.IsBot && !c.IsPlayer &&
                c.IsOnPlayerTeam && c.TeamID == team && !c.IsEscorted)
            {
                referenceBot = c;
                break;
            }
        }

        foreach (var sub in allowedSubs)
        {
            if (sub == null || sub.Removed) { continue; }
            foreach (var connected in sub.GetConnectedSubs())
            {
                if (connected == null || connected.Removed || result.Contains(connected)) { continue; }
                if (IsSafeFriendlyOutpost(connected, team, referenceBot))
                {
                    result.Add(connected);
                }
            }
        }

        return result;
    }

    public static bool IsSafeFriendlyOutpost(Submarine? sub, CharacterTeamType team, Character? referenceBot)
    {
        if (sub == null || sub.Removed || sub.Info == null) { return false; }
        if (!sub.Info.IsOutpost) { return false; }
        if (sub.TeamID != CharacterTeamType.FriendlyNPC) { return false; }
        if (!Character.IsOnFriendlyTeam(team, sub.TeamID)) { return false; }

        // Reject any outpost with genuine lethal threats: husks, monsters, hostile/bandit factions,
        // NPCs actually hostile to our bots, or active lethal combat (Offensive / fighting enemies).
        // Do NOT block on non-lethal theft warnings ("Thief!"), pat-downs, or security Arrest attempts.
        var chars = Character.CharacterList;
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (c == null || c.Removed || c.IsDead || c.IsUnconscious || c.IsHandcuffed) { continue; }
            if (c.Submarine != sub) { continue; }

            if (c.IsHusk) { return false; }
            if (c.TeamID != team && !Character.IsOnFriendlyTeam(team, c.TeamID)) { return false; }

            if (referenceBot != null && c.TeamID != team && !HumanAIController.IsFriendly(referenceBot, c))
            {
                return false;
            }

            if (c.TeamID != team &&
                c.AIController is HumanAIController hai &&
                hai.ObjectiveManager.CurrentObjective is AIObjectiveCombat combat)
            {
                // Ignore non-lethal theft arrests, retreats, or idle combat stubs.
                if (combat.Mode == AIObjectiveCombat.CombatMode.Offensive)
                {
                    return false;
                }

                if (combat.Mode == AIObjectiveCombat.CombatMode.Defensive &&
                    (combat.Enemy == null ||
                     combat.Enemy.IsBot ||
                     !Character.IsOnFriendlyTeam(team, combat.Enemy.TeamID)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public static bool IsAllowedStorageItem(Item item, HashSet<Submarine> allowedSubs)
    {
        if (item == null || item.Removed || item.Prefab == null) { return false; }
        if (item.ConditionPercentage <= 0f) { return false; }
        if (item.Submarine == null || !allowedSubs.Contains(item.Submarine)) { return false; }
        if (item.Illegitimate || item.HasBallastFloraInHull) { return false; }
        if (AutoBuildEntry.IsForbiddenPrefabId(item.Prefab.Identifier.Value)) { return false; }
        if (Item.DeconstructItems.Contains(item)) { return false; }
        if (item.GetComponents<Pickable>().All(p => !p.CanBePicked || p.IsAttached)) { return false; }

        Entity? rootOwner = item.GetRootInventoryOwner();
        if (rootOwner is Character) { return false; }

        if (rootOwner is Item rootItem)
        {
            if (rootItem.Removed || rootItem.Submarine == null || !allowedSubs.Contains(rootItem.Submarine))
            {
                return false;
            }
        }

        for (Item? container = item.Container; container != null; container = container.Container)
        {
            if (container.IsClaimedByBallastFlora) { return false; }
            if (IsDisallowedStorageContainer(container)) { return false; }
        }

        return true;
    }

    public static bool IsAllowedIngredientItem(
        Item item,
        Character bot,
        Fabricator? targetFabricator,
        HashSet<Submarine> allowedSubs,
        bool allowZeroCondition = false,
        HashSet<Submarine>? machineSubs = null)
    {
        if (item == null || item.Removed || item.Prefab == null) { return false; }
        if (!allowZeroCondition && item.ConditionPercentage <= 0f) { return false; }
        if (item.Illegitimate || item.HasBallastFloraInHull) { return false; }
        if (AutoBuildEntry.IsForbiddenPrefabId(item.Prefab.Identifier.Value)) { return false; }
        if (Item.DeconstructItems.Contains(item)) { return false; }
        if (item.GetComponents<Pickable>().All(p => !p.CanBePicked || p.IsAttached)) { return false; }
        if (!item.HasAccess(bot)) { return false; }

        Entity? rootOwner = item.GetRootInventoryOwner();
        if (rootOwner is Character) { return false; }

        HashSet<Submarine> effectiveMachineSubs = machineSubs ?? allowedSubs;
        bool inTargetFabOrLinked = IsInFabricatorInputOrLinked(item, targetFabricator);
        bool inDeconstructorOutput = IsInMachineDeconstructorOutput(item, effectiveMachineSubs);
        bool inMachineFabricatorIO = IsInSafeMachineFabricatorContainer(item, effectiveMachineSubs);

        bool onAllowedSub = item.Submarine != null && allowedSubs.Contains(item.Submarine);
        if (!onAllowedSub && !inTargetFabOrLinked && !inDeconstructorOutput && !inMachineFabricatorIO)
        {
            return false;
        }

        if (!inTargetFabOrLinked && !inDeconstructorOutput && !inMachineFabricatorIO)
        {
            for (Item? container = item.Container; container != null; container = container.Container)
            {
                if (!container.HasAccess(bot)) { return false; }
                if (container.HasTag(Tags.DontTakeItems) || container.HasTag(Tags.DontTakeItemsUnlessEmergency)) { return false; }
                if (container.IsClaimedByBallastFlora) { return false; }

                // Allow retrieving completely empty spent shells (e.g. 0% fuel rods in a reactor
                // or 0% ammo boxes in a turret loader) for recycle/refill recipes.
                bool isSpentShellInDevice = allowZeroCondition &&
                    item.ConditionPercentage <= 0f &&
                    (container.GetComponent<Reactor>() != null || container.HasTag("turretammosource".ToIdentifier()));

                if (!isSpentShellInDevice && IsDisallowedStorageContainer(container)) { return false; }
            }
        }
        else
        {
            for (Item? container = item.Container; container != null; container = container.Container)
            {
                if (!container.HasAccess(bot)) { return false; }
                if (container.IsClaimedByBallastFlora) { return false; }
            }
        }

        Hull? hull = (rootOwner as Item)?.CurrentHull ?? item.CurrentHull;
        if (LoadoutHelpers.IsHullHazardous(hull, bot) || LoadoutHelpers.HullHasEnemy(hull, bot))
        {
            return false;
        }

        return true;
    }

    public static bool IsInFabricatorInputOrLinked(Item item, Fabricator? fabricator)
    {
        if (item == null || fabricator == null || item.ParentInventory == null) { return false; }
        if (item.ParentInventory == fabricator.InputContainer?.Inventory) { return true; }

        // On outposts, never treat linked outpost lockers as free ingredient sources.
        if (fabricator.Item.Submarine?.Info?.IsOutpost == true) { return false; }

        foreach (MapEntity linked in fabricator.Item.linkedTo)
        {
            if (linked is Item linkedItem &&
                linkedItem.GetComponent<ItemContainer>() is { } container &&
                item.ParentInventory == container.Inventory)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsInMachineDeconstructorOutput(Item item, HashSet<Submarine> machineSubs)
    {
        if (item == null || item.Illegitimate || item.ParentInventory?.Owner is not Item containerItem) { return false; }
        if (containerItem.Submarine == null || !machineSubs.Contains(containerItem.Submarine)) { return false; }
        var decon = containerItem.GetComponent<Deconstructor>();
        return decon != null && !decon.DeconstructItemsSimultaneously && item.ParentInventory == decon.OutputContainer?.Inventory;
    }

    private static bool IsInSafeMachineFabricatorContainer(Item item, HashSet<Submarine> machineSubs)
    {
        if (item == null || item.Illegitimate || item.ParentInventory?.Owner is not Item containerItem) { return false; }
        if (containerItem.Submarine == null || !machineSubs.Contains(containerItem.Submarine)) { return false; }
        var fab = containerItem.GetComponent<Fabricator>();
        if (fab == null) { return false; }
        return item.ParentInventory == fab.InputContainer?.Inventory ||
               item.ParentInventory == fab.OutputContainer?.Inventory;
    }

    public static AutoBuildCarryKind GetItemCarryKind(ItemPrefab? prefab)
    {
        if (prefab == null) { return AutoBuildCarryKind.General; }

        bool canFitAny = false;
        bool hasTwoHanded = false;
        bool hasSingleHand = false;

        if (prefab.ConfigElement != null)
        {
            foreach (var elem in prefab.ConfigElement.Elements())
            {
                string slotsAttr = elem.GetAttributeString("slots", string.Empty);
                if (string.IsNullOrWhiteSpace(slotsAttr)) { continue; }

                string[] tokens = slotsAttr.Split(',');
                for (int i = 0; i < tokens.Length; i++)
                {
                    string tok = tokens[i].Trim();
                    if (string.Equals(tok, "Any", StringComparison.OrdinalIgnoreCase))
                    {
                        canFitAny = true;
                    }
                    else if (tok.Contains("RightHand", StringComparison.OrdinalIgnoreCase) &&
                             tok.Contains("LeftHand", StringComparison.OrdinalIgnoreCase))
                    {
                        hasTwoHanded = true;
                    }
                    else if (string.Equals(tok, "RightHand", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(tok, "LeftHand", StringComparison.OrdinalIgnoreCase))
                    {
                        hasSingleHand = true;
                    }
                }
            }
        }

        if (canFitAny) { return AutoBuildCarryKind.General; }
        if (hasTwoHanded && !hasSingleHand) { return AutoBuildCarryKind.TwoHanded; }
        if (hasSingleHand) { return AutoBuildCarryKind.OneHandOnly; }
        return AutoBuildCarryKind.General;
    }

    public static AutoBuildCarryKind GetItemCarryKind(Item? item)
    {
        if (item == null) { return AutoBuildCarryKind.General; }

        bool hasTwoHanded = false;
        bool hasSingleHand = false;
        foreach (var allowed in item.AllowedSlots)
        {
            if (allowed == InvSlotType.Any)
            {
                return AutoBuildCarryKind.General;
            }
            if (allowed == (InvSlotType.LeftHand | InvSlotType.RightHand))
            {
                hasTwoHanded = true;
            }
            else if (allowed is InvSlotType.LeftHand or InvSlotType.RightHand)
            {
                hasSingleHand = true;
            }
        }

        if (hasTwoHanded && !hasSingleHand) { return AutoBuildCarryKind.TwoHanded; }
        if (hasSingleHand) { return AutoBuildCarryKind.OneHandOnly; }
        return AutoBuildCarryKind.General;
    }

    public static int GetItemCharStackSize(ItemPrefab? prefab) =>
        prefab == null ? 1 : Math.Max(1, prefab.MaxStackSizeCharacterInventory);

    public static int GetItemContainerStackSize(ItemPrefab? prefab) =>
        prefab == null ? 1 : Math.Max(1, prefab.MaxStackSize);

    public static BotCarryCapacity ComputeBotCarryCapacity(Character? bot)
    {
        if (bot?.Inventory == null) { return BotCarryCapacity.Default; }

        int freeGeneral = 0;
        int freeHands = 0;
        var inv = bot.Inventory;
        for (int i = 0; i < inv.Capacity; i++)
        {
            InvSlotType slotType = inv.SlotTypes[i];
            bool empty = inv.GetItemAt(i) == null;
            if (!empty) { continue; }

            if (slotType == InvSlotType.Any)
            {
                freeGeneral++;
            }
            else if (slotType is InvSlotType.LeftHand or InvSlotType.RightHand)
            {
                freeHands++;
            }
        }

        var bag = inv.GetItemInLimbSlot(InvSlotType.Bag);
        if (bag?.OwnInventory != null)
        {
            var bagInv = bag.OwnInventory;
            for (int i = 0; i < bagInv.Capacity; i++)
            {
                if (bagInv.GetItemAt(i) == null)
                {
                    freeGeneral++;
                }
            }
        }

        return new BotCarryCapacity(freeGeneral, freeHands);
    }

    public static List<DeconstructOutputSpec> EstimateDeconstructOutputs(ItemPrefab? prefab)
    {
        var result = new List<DeconstructOutputSpec>();
        if (prefab == null) { return result; }

        var counts = new Dictionary<string, (int Count, ItemPrefab OutPrefab)>(StringComparer.OrdinalIgnoreCase);
        foreach (var deconstruct in prefab.DeconstructItems)
        {
            if (deconstruct.RequiredOtherItem.Length > 0) { continue; }
            if (deconstruct.ItemIdentifier.IsEmpty) { continue; }
            if (!ItemPrefab.Prefabs.TryGet(deconstruct.ItemIdentifier, out var outPrefab) || outPrefab == null) { continue; }

            int amt = Math.Max(1, deconstruct.Amount);
            string id = outPrefab.Identifier.Value.ToLowerInvariant();
            if (counts.TryGetValue(id, out var existing))
            {
                counts[id] = (existing.Count + amt, outPrefab);
            }
            else
            {
                counts[id] = (amt, outPrefab);
            }
        }

        foreach (var kvp in counts)
        {
            result.Add(new DeconstructOutputSpec(
                kvp.Key,
                kvp.Value.Count,
                GetItemCharStackSize(kvp.Value.OutPrefab),
                GetItemCarryKind(kvp.Value.OutPrefab)));
        }

        return result;
    }

    public static bool CanSafelyDeconstructItem(Item item)
    {
        if (item == null || item.Removed) { return false; }
        if (item.OwnInventory != null && !item.OwnInventory.IsEmpty())
        {
            var container = item.GetComponent<ItemContainer>();
            if (container != null && container.RemoveContainedItemsOnDeconstruct)
            {
                return false;
            }
        }
        return true;
    }

    public static int CountEquippedByLivingCrew(Identifier prefabId, CharacterTeamType team, double? nowSeconds = null)
    {
        double now = nowSeconds ?? Timing.TotalTimeUnpaused;
        int count = 0;
        var chars = Character.CharacterList;
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (c == null || c.Removed || c.IsDead || c.TeamID != team || c.Inventory == null) { continue; }
            foreach (var item in c.Inventory.FindAllItems(recursive: true))
            {
                if (item != null && !item.Removed && item.ConditionPercentage > 0f &&
                    item.Prefab.Identifier == prefabId &&
                    !AutoBuildCoordinator.Reservations.IsItemReservedByAnyJob(item.ID, now))
                {
                    count++;
                }
            }
        }
        return count;
    }

    public static bool IsSelectedByPlayer(Item machineItem)
    {
        if (machineItem == null || machineItem.Removed) { return false; }

#if CLIENT
        if (Character.Controlled != null && !Character.Controlled.Removed && !Character.Controlled.IsDead &&
            Character.Controlled.SelectedItem == machineItem)
        {
            return true;
        }
#endif

        var chars = Character.CharacterList;
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (c == null || c.Removed || c.IsDead || c.IsBot) { continue; }
            if (c.SelectedItem == machineItem)
            {
                return true;
            }
        }
        return false;
    }

    public static List<Fabricator> FindOnboardFabricators(HashSet<Submarine> allowedSubs, HashSet<Submarine>? machineSubs = null)
    {
        var searchSubs = machineSubs ?? allowedSubs;
        var list = new List<Fabricator>();
        if (searchSubs.Count == 0) { return list; }

        var items = Item.ItemList;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item == null || item.Removed || item.Condition <= 0f || item.IsClaimedByBallastFlora) { continue; }
            if (item.Submarine == null || !searchSubs.Contains(item.Submarine)) { continue; }
            var fab = item.GetComponent<Fabricator>();
            if (fab == null || fab.InputContainer == null || fab.OutputContainer == null) { continue; }
            if (item.CurrentHull == null || item.CurrentHull.FireCount > 0 || item.CurrentHull.LethalPressure > 0f) { continue; }
            bool isOutpost = !allowedSubs.Contains(item.Submarine);
            if (isOutpost && (!fab.HasPower || item.CurrentHull.WaterPercentage > 35f || item.CurrentHull.OxygenPercentage < 40f))
            {
                continue;
            }
            list.Add(fab);
        }

        // Always prefer onboard submarine fabricators over friendly outpost fabricators.
        list.Sort((a, b) =>
        {
            bool aOnSub = a.Item.Submarine != null && allowedSubs.Contains(a.Item.Submarine);
            bool bOnSub = b.Item.Submarine != null && allowedSubs.Contains(b.Item.Submarine);
            return bOnSub.CompareTo(aOnSub);
        });

        return list;
    }

    public static List<Deconstructor> FindOnboardNormalDeconstructors(HashSet<Submarine> allowedSubs, HashSet<Submarine>? machineSubs = null)
    {
        var searchSubs = machineSubs ?? allowedSubs;
        var list = new List<Deconstructor>();
        if (searchSubs.Count == 0) { return list; }

        var items = Item.ItemList;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item == null || item.Removed || item.Condition <= 0f || item.IsClaimedByBallastFlora) { continue; }
            if (item.Submarine == null || !searchSubs.Contains(item.Submarine)) { continue; }
            var decon = item.GetComponent<Deconstructor>();
            if (decon == null || decon.DeconstructItemsSimultaneously || decon.InputContainer == null || decon.OutputContainer == null) { continue; }
            if (item.CurrentHull == null || item.CurrentHull.FireCount > 0 || item.CurrentHull.LethalPressure > 0f) { continue; }
            bool isOutpost = !allowedSubs.Contains(item.Submarine);
            if (isOutpost && (!decon.HasPower || item.CurrentHull.WaterPercentage > 35f || item.CurrentHull.OxygenPercentage < 40f))
            {
                continue;
            }
            list.Add(decon);
        }

        // Always prefer onboard submarine deconstructors over friendly outpost deconstructors.
        list.Sort((a, b) =>
        {
            bool aOnSub = a.Item.Submarine != null && allowedSubs.Contains(a.Item.Submarine);
            bool bOnSub = b.Item.Submarine != null && allowedSubs.Contains(b.Item.Submarine);
            return bOnSub.CompareTo(aOnSub);
        });

        return list;
    }

    public static bool IsSubmarineBotEligible(Character? bot, HashSet<Submarine> allowedSubs, CharacterTeamType team = CharacterTeamType.Team1)
    {
        if (bot == null || bot.Removed || !bot.IsBot || bot.IsDead || bot.IsPlayer) { return false; }
        if (!bot.IsOnPlayerTeam || bot.TeamID != team || bot.IsEscorted) { return false; }
        if (bot.IsUnconscious || bot.Stun > 0f || bot.IsRagdolled || bot.IsHandcuffed) { return false; }
        if (bot.AIController is not HumanAIController) { return false; }
#if CLIENT
        if (Character.Controlled == bot) { return false; }
        var crewManager = GameMain.GameSession?.CrewManager;
        if (crewManager != null && !crewManager.GetCharacters().Contains(bot))
        {
            return false;
        }
#endif

        return bot.Submarine != null && allowedSubs.Contains(bot.Submarine);
    }

    /// <summary>
    /// Refreshes the cached per-turret threat state every 0.5 s so <see cref="IsTurretIdleAndSafe"/>
    /// and <c>AutoBuildObjective.GetPriority()</c> stay strictly O(1).
    /// </summary>
    public static bool RefreshTurretThreats(HashSet<Submarine> allowedSubs, CharacterTeamType team = CharacterTeamType.Team1)
    {
        bool enemiesAboard = false;
        var chars = Character.CharacterList;
        for (int i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (c == null || c.Removed || c.IsDead || c.IsUnconscious || c.IsHandcuffed) { continue; }
            if (c.Submarine != null && allowedSubs.Contains(c.Submarine) && c.TeamID != team &&
                !Character.IsOnFriendlyTeam(team, c.TeamID))
            {
                enemiesAboard = true;
                break;
            }
        }

        var newMap = new Dictionary<ushort, bool>();
        if (allowedSubs.Count > 0)
        {
            var items = Item.ItemList;
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item == null || item.Removed || item.Submarine == null || !allowedSubs.Contains(item.Submarine)) { continue; }
                var turret = item.GetComponent<Turret>();
                if (turret == null) { continue; }

                float range = Math.Max(turret.AIRange, 2500f);
                float rangeSq = range * range;
                Vector2 turretPos = item.WorldPosition;
                bool threatened = enemiesAboard || turret.IsReloading || FabricatorAccess.HasCurrentTarget(turret) || FabricatorAccess.IsTurretCharging(turret);

                if (!threatened)
                {
                    for (int cIdx = 0; cIdx < chars.Count; cIdx++)
                    {
                        var other = chars[cIdx];
                        if (other == null || other.Removed || other.IsDead || other.IsUnconscious) { continue; }
                        if (other.TeamID == team || Character.IsOnFriendlyTeam(team, other.TeamID)) { continue; }
                        if (Vector2.DistanceSquared(turretPos, other.WorldPosition) <= rangeSq)
                        {
                            threatened = true;
                            break;
                        }
                    }
                }

                if (!threatened && Submarine.Loaded != null)
                {
                    foreach (var sub in Submarine.Loaded)
                    {
                        if (sub == null || sub.Removed || allowedSubs.Contains(sub) || sub.Info.IsOutpost) { continue; }
                        if (Character.IsOnFriendlyTeam(team, sub.TeamID)) { continue; }
                        if (Vector2.DistanceSquared(turretPos, sub.WorldPosition) <= (range + 1500f) * (range + 1500f))
                        {
                            threatened = true;
                            break;
                        }
                    }
                }

                newMap[item.ID] = threatened;
            }
        }

        bool anyChanged;
        lock (ThreatLock)
        {
            anyChanged = _anyEnemiesAboard != enemiesAboard || newMap.Count != TurretThreatenedByItemId.Count;
            if (!anyChanged)
            {
                foreach (var kvp in newMap)
                {
                    if (!TurretThreatenedByItemId.TryGetValue(kvp.Key, out bool prev) || prev != kvp.Value)
                    {
                        anyChanged = true;
                        break;
                    }
                }
            }

            _anyEnemiesAboard = enemiesAboard;
            TurretThreatenedByItemId.Clear();
            foreach (var kvp in newMap)
            {
                TurretThreatenedByItemId[kvp.Key] = kvp.Value;
            }
        }

        return anyChanged;
    }

    public static bool IsTurretIdleAndSafe(Turret? turret)
    {
        if (turret == null || turret.Item == null || turret.Item.Removed) { return false; }
        if (turret.IsReloading || FabricatorAccess.IsTurretCharging(turret) || FabricatorAccess.HasCurrentTarget(turret))
        {
            return false;
        }

        lock (ThreatLock)
        {
            if (_anyEnemiesAboard) { return false; }
            return TurretThreatenedByItemId.TryGetValue(turret.Item.ID, out bool threatened) && !threatened;
        }
    }

    private static readonly HashSet<string> DisallowedComponentTypeNames = new(StringComparer.Ordinal)
    {
        "Fabricator",
        "Deconstructor",
        "ResearchStation",
        "GeneticResearchStation",
        "Reactor",
        "Turret",
        "RangedWeapon",
        "MeleeWeapon",
        "RepairTool",
        "LightComponent",
        "Sonar",
        "StatusHUD"
    };

    private static bool IsDisallowedStorageContainer(Item container)
    {
        if (container.HasTag(Tags.DivingGear) ||
            container.HasTag(Tags.HeavyDivingGear) ||
            container.HasTag(Tags.LightDivingGear) ||
            container.HasTag("turretammosource".ToIdentifier()))
        {
            return true;
        }

        foreach (var comp in container.Components)
        {
            if (DisallowedComponentTypeNames.Contains(comp.GetType().Name))
            {
                return true;
            }
        }

        return false;
    }
}
