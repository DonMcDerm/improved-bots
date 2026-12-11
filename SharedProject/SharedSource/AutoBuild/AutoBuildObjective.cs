using System;
using System.Collections.Generic;
using System.Linq;
using ImprovedBots.Core.AutoBuild;
using ImprovedBots.Loadout;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace ImprovedBots.AutoBuild;

/// <summary>
/// AI objective executing an assigned <see cref="AutoBuildJob"/>: hauling ingredients,
/// clearing machine space, starting/waiting on fabricators, storing outputs via
/// <see cref="HumanAIController.FindSuitableContainer"/>, and loading deconstructors.
/// </summary>
public sealed class AutoBuildObjective : AIObjective
{
    public const float DefaultBasePriority = 15f;
    public const float PowerLossYieldSeconds = 10f;

    public override Identifier Identifier { get; set; } = "improvedbots.autobuild".ToIdentifier();
    public override bool ForceRun => true;
    public override bool AllowMultipleInstances => false;
    protected override bool AllowOutsideSubmarine => false;
    protected override bool AllowInFriendlySubs => true;
    protected override bool RequireOneHandAvailable => true;
    protected override bool RequireBothHandsAvailable => _needBothHands;

    public Guid? ActiveJobId { get; private set; }

    private AIObjectiveGoTo? _goToObjective;
    private bool _needBothHands;
    private int _findContainerIndex;
    private Item? _targetStoreContainer;
    private readonly List<Item> _ignoredContainers = new();

    public AutoBuildObjective(Character character, AIObjectiveManager objectiveManager, float priorityModifier = 1f)
        : base(character, objectiveManager, priorityModifier)
    {
        AbandonIfDisallowed = false;
    }

    public void SetJob(Guid jobId)
    {
        if (ActiveJobId != jobId)
        {
            ActiveJobId = jobId;
            _goToObjective = null;
            subObjectives.Clear();
            _findContainerIndex = 0;
            _targetStoreContainer = null;
            _ignoredContainers.Clear();
            _needBothHands = false;
        }
    }

    public void ClearJob()
    {
        ActiveJobId = null;
        _goToObjective = null;
        subObjectives.Clear();
        _findContainerIndex = 0;
        _targetStoreContainer = null;
        _ignoredContainers.Clear();
        _needBothHands = false;
    }

    protected override float GetPriority()
    {
        if (!IsAllowed || !ActiveJobId.HasValue) { return 0f; }
        if (AutoBuildHelpers.AnyEnemiesAboard) { return 0f; }

        var job = AutoBuildCoordinator.GetJob(ActiveJobId.Value);
        if (job == null || job.AssignedBotId != character.ID ||
            job.Phase is AutoBuildJobPhase.Completed or AutoBuildJobPhase.Cancelled)
        {
            return 0f;
        }

        if (character.Removed || character.IsDead || !character.IsBot || character.IsPlayer ||
            character.IsUnconscious || character.Stun > 0f || character.IsRagdolled || character.IsHandcuffed)
        {
            return 0f;
        }

#if CLIENT
        if (Character.Controlled == character) { return 0f; }
#endif

        // Idle turret preemption: elevate above turret order ONLY when the sole higher blocker
        // is an idle, unthreatened Turret order and no other order/objective exceeds BasePriority.
        if (objectiveManager.CurrentOrder is AIObjectiveOperateItem op &&
            op.Component is Turret turret &&
            AutoBuildHelpers.IsTurretIdleAndSafe(turret))
        {
            bool otherBlocker = false;
            var orders = objectiveManager.CurrentOrders;
            for (int i = 0; i < orders.Count; i++)
            {
                var ordObj = orders[i].Objective;
                if (ordObj != null && ordObj != op && ordObj.Priority > DefaultBasePriority)
                {
                    otherBlocker = true;
                    break;
                }
            }

            if (!otherBlocker)
            {
                var objs = objectiveManager.Objectives;
                for (int i = 0; i < objs.Count; i++)
                {
                    var o = objs[i];
                    if (o != null && o != this && o is not AIObjectiveIdle && o.Priority > DefaultBasePriority)
                    {
                        otherBlocker = true;
                        break;
                    }
                }
            }

            if (!otherBlocker)
            {
                return Math.Min(op.Priority + 1f, AIObjectiveManager.EmergencyObjectivePriority - 1f);
            }
        }

        return DefaultBasePriority;
    }

    public override void Reset()
    {
        base.Reset();
        _goToObjective = null;
    }

    protected override bool CheckObjectiveState() => false;

    public override void OnDeselected()
    {
        base.OnDeselected();
        if (!ActiveJobId.HasValue) { return; }

        var job = AutoBuildCoordinator.GetJob(ActiveJobId.Value);
        if (job != null && !job.FabricationStarted)
        {
            AutoBuildCoordinator.DetachBotFromJob(job.Id, abortIfUnstarted: true);
            ClearJob();
        }
    }

    protected override void Act(float deltaTime)
    {
        if (!ActiveJobId.HasValue)
        {
            ClearJob();
            return;
        }

        var job = AutoBuildCoordinator.GetJob(ActiveJobId.Value);
        if (job == null || job.AssignedBotId != character.ID)
        {
            ClearJob();
            return;
        }

        var allowedSubs = AutoBuildHelpers.GetAllowedSubmarines(character.TeamID);
        var machineSubs = AutoBuildHelpers.GetMachineSubmarines(allowedSubs, character.TeamID);
        if (!AutoBuildHelpers.IsSubmarineBotEligible(character, machineSubs))
        {
            AutoBuildCoordinator.DetachBotFromJob(job.Id, abortIfUnstarted: true);
            ClearJob();
            return;
        }

        switch (job.Phase)
        {
            case AutoBuildJobPhase.GatheringIngredients:
                ActGatherIngredients(job, allowedSubs);
                break;
            case AutoBuildJobPhase.ClearingMachine:
                ActClearMachineOutput(job);
                break;
            case AutoBuildJobPhase.StartingFabricator:
                ActStartFabricator(job);
                break;
            case AutoBuildJobPhase.WaitingForFabricator:
                ActWaitForFabricator(job);
                break;
            case AutoBuildJobPhase.CollectingOutput:
            case AutoBuildJobPhase.StoringOutput:
                ActCollectAndStoreOutput(job, allowedSubs, machineSubs);
                break;
            case AutoBuildJobPhase.DeconstructingItem:
                ActDeconstructItem(job, allowedSubs);
                break;
            case AutoBuildJobPhase.WaitingForDeconstructor:
                ActWaitForDeconstructor(job);
                break;
            default:
                ClearJob();
                break;
        }
    }

    private void ActGatherIngredients(AutoBuildJob job, HashSet<Submarine> allowedSubs)
    {
        var fab = GetFabricator(job.MachineItemId);
        if (fab == null || AutoBuildHelpers.IsSelectedByPlayer(fab.Item))
        {
            AbortOrCollectOutputs(job);
            return;
        }

        // Collect all remaining reserved ingredients not yet in fabricator InputContainer or linked containers.
        var carried = new List<Item>();
        var uncarried = new List<Item>();
        for (int i = job.ReservedIngredientIds.Count - 1; i >= 0; i--)
        {
            var candidate = Entity.FindEntityByID(job.ReservedIngredientIds[i]) as Item;
            if (candidate == null || candidate.Removed)
            {
                if (job.CraftsCompleted > 0 || job.ProducedItemIds.Count > 0)
                {
                    job.ReservedIngredientIds.RemoveAt(i);
                    continue;
                }
                AbortJob(job);
                return;
            }
            if (AutoBuildHelpers.IsInFabricatorInputOrLinked(candidate, fab)) { continue; }

            if (candidate.GetRootInventoryOwner() == character)
            {
                carried.Add(candidate);
            }
            else
            {
                uncarried.Add(candidate);
            }
        }

        if (carried.Count == 0 && uncarried.Count == 0)
        {
            job.Phase = AutoBuildJobPhase.ClearingMachine;
            return;
        }

        // Deposit any carried ingredients if we are already at the fabricator.
        if (carried.Count > 0 && IsWithinReach(fab.Item))
        {
            if (AutoBuildHelpers.IsSelectedByPlayer(fab.Item))
            {
                AbortOrCollectOutputs(job);
                return;
            }

            int depositedCount = 0;
            for (int i = 0; i < carried.Count; i++)
            {
                var ing = carried[i];
                if (EnsureContainerSpaceFor(fab.InputContainer, ing, job.ReservedIngredientIds) &&
                    fab.InputContainer.Inventory.TryPutItem(ing, character, createNetworkEvent: true))
                {
                    depositedCount++;
                }
                else if (job.CraftsPlanned <= 1)
                {
                    AbortOrCollectOutputs(job);
                    return;
                }
                else
                {
                    // Multi-craft overflow: fabricator input is full for now; keep remaining inputs in pockets
                    // until the next craft consumes slots and frees space in InputContainer.
                    break;
                }
            }

            _needBothHands = false;
            if (uncarried.Count == 0)
            {
                if (depositedCount == 0 && fab.InputContainer.Inventory.IsEmpty())
                {
                    AbortOrCollectOutputs(job);
                    return;
                }
                job.Phase = AutoBuildJobPhase.ClearingMachine;
            }
            return;
        }

        // If carrying items and no uncarried items remain, head to the fabricator.
        if (uncarried.Count == 0)
        {
            NavigateTo(fab.Item, null, () =>
            {
                AutoBuildCoordinator.MarkEntityUnreachableForBot(character.ID, fab.Item.ID, Timing.TotalTimeUnpaused);
                AbortOrCollectOutputs(job);
            });
            return;
        }

        if (carried.Count > 0)
        {
            if (!_needBothHands && TryAcquireReachableIngredients(uncarried, out bool pickedAny) && pickedAny)
            {
                return;
            }

            // If we still have carry space and there are uncarried ingredients at another locker on the sub
            // (e.g. Iron in one cabinet and Carbon in another), grab those too before walking to the fabricator!
            if (!_needBothHands && HasFreeCarrySpaceFor(uncarried[0]))
            {
                Item nextIng = uncarried[0];
                Entity nextRoot = nextIng.GetRootInventoryOwner() ?? nextIng;
                Hull? nextHull = (nextRoot as Item)?.CurrentHull ?? nextIng.CurrentHull;
                if (!LoadoutHelpers.IsHullHazardous(nextHull, character) && !LoadoutHelpers.HullHasEnemy(nextHull, character))
                {
                    if (IsWithinReach(nextRoot) && character.CurrentHull == nextHull)
                    {
                        if (TryAcquireReachableIngredients(uncarried, out bool grabbedMore) && grabbedMore)
                        {
                            return;
                        }
                    }
                    else
                    {
                        NavigateTo(nextRoot, () =>
                        {
                            TryAcquireReachableIngredients(uncarried, out _);
                        }, () =>
                        {
                            AutoBuildCoordinator.MarkEntityUnreachableForBot(character.ID, nextRoot.ID, Timing.TotalTimeUnpaused);
                            AbortOrCollectOutputs(job);
                        });
                        return;
                    }
                }
            }

            NavigateTo(fab.Item, null, () =>
            {
                AutoBuildCoordinator.MarkEntityUnreachableForBot(character.ID, fab.Item.ID, Timing.TotalTimeUnpaused);
                AbortOrCollectOutputs(job);
            });
            return;
        }

        // Nothing carried yet: pick up from the first uncarried ingredient's location (batching any others in reach).
        Item firstIng = uncarried[0];
        _needBothHands = RequiresTwoHands(firstIng);
        Entity rootOwner = firstIng.GetRootInventoryOwner() ?? firstIng;
        Hull? targetHull = (rootOwner as Item)?.CurrentHull ?? firstIng.CurrentHull;
        if (LoadoutHelpers.IsHullHazardous(targetHull, character) || LoadoutHelpers.HullHasEnemy(targetHull, character))
        {
            AbortJob(job);
            return;
        }

        if (IsWithinReach(rootOwner) && character.CurrentHull == targetHull)
        {
            if (!TryAcquireReachableIngredients(uncarried, out bool pickedAny) || !pickedAny)
            {
                AbortJob(job);
            }
            return;
        }

        NavigateTo(rootOwner, () =>
        {
            TryAcquireReachableIngredients(uncarried, out _);
        }, () =>
        {
            AutoBuildCoordinator.MarkEntityUnreachableForBot(character.ID, rootOwner.ID, Timing.TotalTimeUnpaused);
            AbortJob(job);
        });
    }

    private bool TryAcquireReachableIngredients(List<Item> uncarried, out bool pickedAny)
    {
        pickedAny = false;
        for (int i = 0; i < uncarried.Count; i++)
        {
            var ing = uncarried[i];
            if (ing == null || ing.Removed || ing.GetRootInventoryOwner() == character) { continue; }

            Entity root = ing.GetRootInventoryOwner() ?? ing;
            Hull? hull = (root as Item)?.CurrentHull ?? ing.CurrentHull;
            if (LoadoutHelpers.IsHullHazardous(hull, character) || LoadoutHelpers.HullHasEnemy(hull, character))
            {
                continue;
            }
            if (!IsWithinReach(root) || character.CurrentHull != hull) { continue; }

            bool twoHanded = RequiresTwoHands(ing);
            if (twoHanded && pickedAny)
            {
                break;
            }

            if (TryAcquireItem(ing))
            {
                pickedAny = true;
                if (twoHanded)
                {
                    _needBothHands = true;
                    break;
                }
            }
            else if (pickedAny)
            {
                // Inventory full for additional items; head back to deposit what we already grabbed.
                break;
            }
        }
        return pickedAny;
    }

    private void ActClearMachineOutput(AutoBuildJob job)
    {
        var fab = GetFabricator(job.MachineItemId);
        if (fab == null || AutoBuildHelpers.IsSelectedByPlayer(fab.Item))
        {
            AbortJob(job);
            return;
        }

        var recipes = FabricatorAccess.GetRecipes(fab);
        if (!recipes.TryGetValue(job.RecipeHash, out var recipe))
        {
            AbortJob(job);
            return;
        }

        if (!fab.OutputContainer.Inventory.CanProbablyBePut(recipe.TargetItem, recipe.OutCondition * recipe.TargetItem.Health))
        {
            if (!IsWithinReach(fab.Item))
            {
                NavigateTo(fab.Item, null, () => AbortJob(job));
                return;
            }

            // Drop blocking non-illegitimate items on floor to make output room (never touch outpost-owned items).
            var items = new List<Item>(fab.OutputContainer.Inventory.AllItemsMod);
            for (int i = items.Count - 1; i >= 0; i--)
            {
                var blocking = items[i];
                if (blocking != null && !blocking.Removed && !blocking.Illegitimate)
                {
                    blocking.Drop(character, createNetworkEvent: true);
                    if (fab.OutputContainer.Inventory.CanProbablyBePut(recipe.TargetItem, recipe.OutCondition * recipe.TargetItem.Health))
                    {
                        break;
                    }
                }
            }

            if (!fab.OutputContainer.Inventory.CanProbablyBePut(recipe.TargetItem, recipe.OutCondition * recipe.TargetItem.Health))
            {
                AbortJob(job);
                return;
            }
        }

        job.Phase = AutoBuildJobPhase.StartingFabricator;
    }

    private void ActStartFabricator(AutoBuildJob job)
    {
        var fab = GetFabricator(job.MachineItemId);
        if (fab == null || AutoBuildHelpers.IsSelectedByPlayer(fab.Item) || fab.IsActive)
        {
            AbortJob(job);
            return;
        }

        if (!IsWithinReach(fab.Item))
        {
            NavigateTo(fab.Item, null, () => AbortJob(job));
            return;
        }

        if (!fab.HasPower)
        {
            AbortJob(job);
            return;
        }

        var recipes = FabricatorAccess.GetRecipes(fab);
        if (!recipes.TryGetValue(job.RecipeHash, out var recipe))
        {
            AbortJob(job);
            return;
        }

        job.ProducedCountBeforeCurrentCraft = job.ProducedItemIds.Count;
        job.CurrentCraftCounted = false;
        job.FabricationFinishedAt = null;

        AutoBuildCoordinator.HookFabricatorOutput(fab, job);
        FabricatorAccess.StartFabricating(fab, recipe, character);

        if (!fab.IsActive)
        {
            AbortOrCollectOutputs(job);
            return;
        }

        job.FabricationStarted = true;
        job.Phase = AutoBuildJobPhase.WaitingForFabricator;
        job.PowerLostSince = 0.0;

        if (!job.AnnouncedStart)
        {
            job.AnnouncedStart = true;
            string itemName = recipe.TargetItem.Name.Value;
            if (job.Kind == AutoBuildActionKind.QualityReplace)
            {
                string msg = Localization.GetFormatted("improvedbots.autobuild.chat.upgrading", ("[itemname]", itemName)).Value;
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    character.Speak(msg, delay: 1f, identifier: "improvedbots.autobuild.start".ToIdentifier(), minDurationBetweenSimilar: 5f);
                }
            }
            else
            {
                string msg = Localization.GetFormatted("improvedbots.autobuild.chat.building", ("[itemname]", itemName)).Value;
                if (!string.IsNullOrWhiteSpace(msg))
                {
                    character.Speak(msg, delay: 1f, identifier: "improvedbots.autobuild.start".ToIdentifier(), minDurationBetweenSimilar: 5f);
                }
            }
        }
    }

    private void ActWaitForFabricator(AutoBuildJob job)
    {
        var fab = GetFabricator(job.MachineItemId);
        if (fab == null)
        {
            AbortOrCollectOutputs(job);
            return;
        }

        if (Vector2.Distance(character.WorldPosition, fab.Item.WorldPosition) > AIObjectiveGetItem.DefaultReach)
        {
            NavigateTo(fab.Item, null, null);
            return;
        }

        if (!fab.IsActive)
        {
            // Fallback harvest in case output spawned into OutputContainer right as fab stopped.
            double now = Timing.TotalTimeUnpaused;
            foreach (var outItem in fab.OutputContainer.Inventory.AllItemsMod)
            {
                if (outItem != null && !outItem.Removed &&
                    string.Equals(outItem.Prefab.Identifier.Value, job.PrefabId, StringComparison.OrdinalIgnoreCase) &&
                    !job.ProducedItemIds.Contains(outItem.ID))
                {
                    job.ProducedItemIds.Add(outItem.ID);
                    AutoBuildCoordinator.Reservations.TryReserveItem(outItem.ID, job.Id, character.ID, now);
                }
            }

            if (job.ProducedItemIds.Count > job.ProducedCountBeforeCurrentCraft)
            {
                if (!job.CurrentCraftCounted)
                {
                    job.CurrentCraftCounted = true;
                    job.CraftsCompleted++;
                }

                // Pull finished outputs from OutputContainer into the bot's freed input slots right away
                // so OutputContainer stays clear for subsequent crafts in this batch.
                PullProducedItemsFromContainer(job, fab.OutputContainer.Inventory);

                // Prune consumed ingredient IDs.
                for (int i = job.ReservedIngredientIds.Count - 1; i >= 0; i--)
                {
                    if (Entity.FindEntityByID(job.ReservedIngredientIds[i]) is not Item ing || ing.Removed)
                    {
                        job.ReservedIngredientIds.RemoveAt(i);
                    }
                }

                if (job.HasRemainingCrafts && !AutoBuildHelpers.IsSelectedByPlayer(fab.Item))
                {
                    // Deposit any overflow ingredients we are still carrying into newly freed InputContainer slots.
                    bool anyUncarried = false;
                    for (int i = 0; i < job.ReservedIngredientIds.Count; i++)
                    {
                        if (Entity.FindEntityByID(job.ReservedIngredientIds[i]) is not Item ing || ing.Removed) { continue; }
                        if (AutoBuildHelpers.IsInFabricatorInputOrLinked(ing, fab)) { continue; }
                        if (ing.GetRootInventoryOwner() == character)
                        {
                            if (EnsureContainerSpaceFor(fab.InputContainer, ing, job.ReservedIngredientIds))
                            {
                                fab.InputContainer.Inventory.TryPutItem(ing, character, createNetworkEvent: true);
                            }
                        }
                        else
                        {
                            anyUncarried = true;
                        }
                    }

                    if (!anyUncarried && job.ReservedIngredientIds.Count > 0)
                    {
                        job.Phase = AutoBuildJobPhase.ClearingMachine;
                        return;
                    }
                }

                job.Phase = AutoBuildJobPhase.CollectingOutput;
                return;
            }
        }

        character.AIController.SteeringManager.Reset();

        if (FabricatorAccess.IsPaused(fab))
        {
            double now = Timing.TotalTimeUnpaused;
            if (job.PowerLostSince <= 0.0)
            {
                job.PowerLostSince = now;
            }
            else if (now - job.PowerLostSince > PowerLossYieldSeconds)
            {
                // Yield bot so it can go fix the reactor, leaving ActiveFabricatorJob alive.
                AutoBuildCoordinator.DetachBotFromJob(job.Id, abortIfUnstarted: false);
                ClearJob();
            }
        }
        else
        {
            job.PowerLostSince = 0.0;
        }
    }

    private void ActCollectAndStoreOutput(AutoBuildJob job, HashSet<Submarine> allowedSubs, HashSet<Submarine> machineSubs)
    {
        if (job.ProducedItemIds.Count == 0)
        {
            (character.AIController as HumanAIController)?.ReequipUnequipped();
            AutoBuildCoordinator.CompleteJob(job.Id);
            ClearJob();
            return;
        }

        ushort targetId = job.ProducedItemIds[0];
        if (Entity.FindEntityByID(targetId) is not Item outItem || outItem.Removed)
        {
            job.ProducedItemIds.RemoveAt(0);
            return;
        }

        // Quality replacement evaluation on first collected output item
        if (job.Kind == AutoBuildActionKind.QualityReplace && job.TargetOldItemId.HasValue)
        {
            if (outItem.Quality > job.TargetOldItemQuality)
            {
                AutoBuildCoordinator.RetryTracker.RecordSuccess(job.TargetOldItemId.Value);
                if (!StoreSingleItem(outItem, allowedSubs, out bool waiting))
                {
                    if (waiting) { return; }
                }
                job.ProducedItemIds.RemoveAt(0);

                if (job.ProducedItemIds.Count == 0)
                {
                    // Now deconstruct the old lower-quality item
                    var decons = AutoBuildHelpers.FindOnboardNormalDeconstructors(allowedSubs, machineSubs);
                    var freeDecon = decons.Find(d =>
                        !d.IsActive &&
                        !AutoBuildHelpers.IsSelectedByPlayer(d.Item) &&
                        !AutoBuildCoordinator.Reservations.IsMachineReservedByOtherJob(d.Item.ID, job.Id, Timing.TotalTimeUnpaused));
                    if (freeDecon != null &&
                        AutoBuildCoordinator.Reservations.TryReserveMachine(freeDecon.Item.ID, job.Id, character.ID, Timing.TotalTimeUnpaused))
                    {
                        job.MachineItemId = freeDecon.Item.ID;
                        job.TargetDeconstructItemId = job.TargetOldItemId;
                        job.TargetOldItemId = null;
                        job.Phase = AutoBuildJobPhase.DeconstructingItem;
                        _findContainerIndex = 0;
                        _ignoredContainers.Clear();
                        return;
                    }

                    // No deconstructor currently free: finish cleanly; Max/next scan or manual cleanup handles old item.
                    (character.AIController as HumanAIController)?.ReequipUnequipped();
                    AutoBuildCoordinator.CompleteJob(job.Id);
                    ClearJob();
                }
                return;
            }
            else
            {
                AutoBuildCoordinator.RetryTracker.RecordFailure(
                    job.TargetOldItemId.Value,
                    job.BotCapabilitySignature,
                    Timing.TotalTimeUnpaused);

                var decons = AutoBuildHelpers.FindOnboardNormalDeconstructors(allowedSubs, machineSubs);
                var freeDecon = decons.Find(d =>
                    !d.IsActive &&
                    !AutoBuildHelpers.IsSelectedByPlayer(d.Item) &&
                    !AutoBuildCoordinator.Reservations.IsMachineReservedByOtherJob(d.Item.ID, job.Id, Timing.TotalTimeUnpaused));
                if (freeDecon != null &&
                    AutoBuildCoordinator.Reservations.TryReserveMachine(freeDecon.Item.ID, job.Id, character.ID, Timing.TotalTimeUnpaused))
                {
                    job.MachineItemId = freeDecon.Item.ID;
                    job.TargetDeconstructItemId = outItem.ID;
                    job.TargetOldItemId = null;
                    job.Phase = AutoBuildJobPhase.DeconstructingItem;
                    return;
                }

                // Fallback: drop failed roll next to fabricator if no deconstructor is free
                outItem.Drop(character, createNetworkEvent: true);
                job.ProducedItemIds.RemoveAt(0);
                AutoBuildCoordinator.CompleteJob(job.Id);
                ClearJob();
                return;
            }
        }

        // Standard Build / outpost Deconstruct batch output collection & storage:
        // First pick up ALL uncarried produced items from the machine while standing there so we carry
        // the entire batch back to the sub in a single trip instead of one item per trip.
        bool anyCarriedOutput = false;
        Item? firstUncarried = null;
        for (int i = job.ProducedItemIds.Count - 1; i >= 0; i--)
        {
            if (Entity.FindEntityByID(job.ProducedItemIds[i]) is not Item pItem || pItem.Removed)
            {
                job.ProducedItemIds.RemoveAt(i);
                continue;
            }
            if (pItem.GetRootInventoryOwner() == character)
            {
                anyCarriedOutput = true;
            }
            else if (firstUncarried == null)
            {
                firstUncarried = pItem;
            }
        }

        if (job.ProducedItemIds.Count == 0)
        {
            (character.AIController as HumanAIController)?.ReequipUnequipped();
            AutoBuildCoordinator.CompleteJob(job.Id);
            ClearJob();
            return;
        }

        if (firstUncarried != null && (!anyCarriedOutput || HasFreeCarrySpaceFor(firstUncarried)))
        {
            Entity grabRoot = firstUncarried.GetRootInventoryOwner() ?? firstUncarried;
            if (!IsWithinReach(grabRoot))
            {
                NavigateTo(grabRoot, () => GrabAllReachableProducedItems(job), null);
                return;
            }

            if (GrabAllReachableProducedItems(job) > 0)
            {
                return;
            }
        }

        // Store carried items first (or the first item if none are carried yet).
        int storeIdx = 0;
        for (int i = 0; i < job.ProducedItemIds.Count; i++)
        {
            if (Entity.FindEntityByID(job.ProducedItemIds[i]) is Item cand && !cand.Removed &&
                cand.GetRootInventoryOwner() == character)
            {
                storeIdx = i;
                break;
            }
        }

        if (Entity.FindEntityByID(job.ProducedItemIds[storeIdx]) is not Item itemToStore || itemToStore.Removed)
        {
            job.ProducedItemIds.RemoveAt(storeIdx);
            return;
        }

        Item? prevStoreContainer = _targetStoreContainer;
        if (!StoreSingleItem(itemToStore, allowedSubs, out bool isWaiting))
        {
            if (isWaiting) { return; }
        }

        job.ProducedItemIds.RemoveAt(storeIdx);
        _findContainerIndex = 0;
        _ignoredContainers.Clear();

        // Reuse the same locker for the next item in the batch if it is still within reach and accepts it.
        _targetStoreContainer = null;
        if (prevStoreContainer != null && !prevStoreContainer.Removed &&
            IsWithinReach(prevStoreContainer) &&
            job.ProducedItemIds.Count > 0 &&
            Entity.FindEntityByID(job.ProducedItemIds[0]) is Item nextOut && !nextOut.Removed &&
            nextOut.GetRootInventoryOwner() == character &&
            prevStoreContainer.GetComponent<ItemContainer>() is { } nextCont &&
            nextCont.Inventory.CanBePut(nextOut))
        {
            _targetStoreContainer = prevStoreContainer;
        }

        if (job.ProducedItemIds.Count == 0)
        {
            string msg = Localization.GetFormatted("improvedbots.autobuild.chat.finished", ("[itemname]", itemToStore.Prefab.Name.Value)).Value;
            if (!string.IsNullOrWhiteSpace(msg))
            {
                character.Speak(msg, identifier: "improvedbots.autobuild.finished".ToIdentifier(), minDurationBetweenSimilar: 5f);
            }

            (character.AIController as HumanAIController)?.ReequipUnequipped();
            AutoBuildCoordinator.CompleteJob(job.Id);
            ClearJob();
        }
    }

    private bool StoreSingleItem(Item outItem, HashSet<Submarine> allowedSubs, out bool waiting)
    {
        waiting = false;

        // First pick up the item if not carried by bot
        if (outItem.GetRootInventoryOwner() != character)
        {
            _needBothHands = RequiresTwoHands(outItem);
            Entity root = outItem.GetRootInventoryOwner() ?? outItem;
            if (!IsWithinReach(root))
            {
                waiting = true;
                NavigateTo(root, () => { if (!outItem.Removed) { TryAcquireItem(outItem); } }, () => outItem.Drop(character, true));
                return false;
            }

            if (!TryAcquireItem(outItem))
            {
                outItem.Drop(character, createNetworkEvent: true);
                _needBothHands = false;
                return false;
            }
        }

        // Find suitable container using Barotrauma's HumanAIController.FindSuitableContainer
        if (_targetStoreContainer == null)
        {
            bool searchDone = HumanAIController.FindSuitableContainer(
                character,
                outItem,
                _ignoredContainers,
                ref _findContainerIndex,
                out _targetStoreContainer);

            if (!searchDone)
            {
                waiting = true;
                return false;
            }
        }

        Item? suitableContainer = _targetStoreContainer;
        if (suitableContainer != null &&
            !suitableContainer.Removed &&
            (suitableContainer.Submarine == null || !allowedSubs.Contains(suitableContainer.Submarine)))
        {
            // Never store crafted/deconstructed items in an outpost cabinet — keep searching for a container on the player's sub.
            _ignoredContainers.Add(suitableContainer);
            _targetStoreContainer = null;
            _findContainerIndex = 0;
            waiting = true;
            return false;
        }

        if (suitableContainer == null ||
            suitableContainer.Removed ||
            suitableContainer.Submarine == null ||
            !allowedSubs.Contains(suitableContainer.Submarine) ||
            LoadoutHelpers.IsHullHazardous(suitableContainer.CurrentHull, character) ||
            LoadoutHelpers.HullHasEnemy(suitableContainer.CurrentHull, character))
        {
            // If we're standing in a friendly outpost, carry the item back onto our sub before dropping on the floor.
            if (character.Submarine == null || !allowedSubs.Contains(character.Submarine))
            {
                var homeSub = Submarine.MainSub ?? allowedSubs.FirstOrDefault();
                var homeHull = homeSub?.GetHulls(alsoFromConnectedSubs: false)
                    .FirstOrDefault(h => h != null && !LoadoutHelpers.IsHullHazardous(h, character) && !LoadoutHelpers.HullHasEnemy(h, character));
                if (homeHull != null)
                {
                    waiting = true;
                    NavigateTo(homeHull, null, () =>
                    {
                        outItem.Drop(character, createNetworkEvent: true);
                        _targetStoreContainer = null;
                        _needBothHands = false;
                    });
                    return false;
                }
            }

            // No storage available on our sub: drop on our sub floor
            outItem.Drop(character, createNetworkEvent: true);
            _targetStoreContainer = null;
            _needBothHands = false;
            return true;
        }

        if (!IsWithinReach(suitableContainer))
        {
            waiting = true;
            NavigateTo(suitableContainer, null, () =>
            {
                _ignoredContainers.Add(suitableContainer);
                _targetStoreContainer = null;
                _findContainerIndex = 0;
            });
            return false;
        }

        var containerComp = suitableContainer.GetComponent<ItemContainer>();
        if (containerComp == null || !containerComp.Inventory.TryPutItem(outItem, character, createNetworkEvent: true))
        {
            _ignoredContainers.Add(suitableContainer);
            _targetStoreContainer = null;
            _findContainerIndex = 0;
            waiting = true;
            return false;
        }

        _targetStoreContainer = null;
        _needBothHands = false;
        return true;
    }

    private void ActDeconstructItem(AutoBuildJob job, HashSet<Submarine> allowedSubs)
    {
        if (job.TargetDeconstructItemIds.Count == 0 && job.TargetDeconstructItemId.HasValue)
        {
            job.TargetDeconstructItemIds.Add(job.TargetDeconstructItemId.Value);
        }

        var machineItem = Entity.FindEntityByID(job.MachineItemId) as Item;
        var decon = machineItem?.GetComponent<Deconstructor>();
        if (decon == null || machineItem!.Removed || decon.DeconstructItemsSimultaneously ||
            AutoBuildHelpers.IsSelectedByPlayer(machineItem))
        {
            AbortOrCollectOutputs(job);
            return;
        }

        bool isOutpostDecon = machineItem.Submarine != null && !allowedSubs.Contains(machineItem.Submarine);

        var carried = new List<Item>();
        var uncarried = new List<Item>();
        bool anyInDeconInput = false;

        for (int i = job.TargetDeconstructItemIds.Count - 1; i >= 0; i--)
        {
            if (Entity.FindEntityByID(job.TargetDeconstructItemIds[i]) is not Item tItem || tItem.Removed)
            {
                job.TargetDeconstructItemIds.RemoveAt(i);
                continue;
            }

            if (tItem.ParentInventory == decon.InputContainer.Inventory)
            {
                anyInDeconInput = true;
                continue;
            }

            if (tItem.GetRootInventoryOwner() == character)
            {
                carried.Add(tItem);
            }
            else
            {
                uncarried.Add(tItem);
            }
        }

        job.TargetDeconstructItemId = job.TargetDeconstructItemIds.Count > 0 ? job.TargetDeconstructItemIds[0] : null;

        if (carried.Count == 0 && uncarried.Count == 0)
        {
            if (anyInDeconInput)
            {
                EnsureOutpostDeconSnapshot(job, decon, isOutpostDecon);
                decon.SetActive(true, character, createNetworkEvent: true);
                if (isOutpostDecon)
                {
                    job.Phase = AutoBuildJobPhase.WaitingForDeconstructor;
                    return;
                }
            }

            if (job.ProducedItemIds.Count > 0)
            {
                job.Phase = AutoBuildJobPhase.CollectingOutput;
                return;
            }

            (character.AIController as HumanAIController)?.ReequipUnequipped();
            AutoBuildCoordinator.CompleteJob(job.Id);
            ClearJob();
            return;
        }

        // Gather all uncarried excess items into bot inventory in one sweep before walking to the deconstructor.
        if (uncarried.Count > 0 && (carried.Count == 0 || (!_needBothHands && HasFreeCarrySpaceFor(uncarried[0]))))
        {
            Item nextTarget = uncarried[0];
            _needBothHands = RequiresTwoHands(nextTarget);
            Entity root = nextTarget.GetRootInventoryOwner() ?? nextTarget;
            Hull? targetHull = (root as Item)?.CurrentHull ?? nextTarget.CurrentHull;
            if (LoadoutHelpers.IsHullHazardous(targetHull, character) || LoadoutHelpers.HullHasEnemy(targetHull, character))
            {
                AbortOrCollectOutputs(job);
                return;
            }

            if (IsWithinReach(root) && character.CurrentHull == targetHull)
            {
                if (!TryAcquireReachableIngredients(uncarried, out bool pickedAny) || !pickedAny)
                {
                    if (carried.Count == 0)
                    {
                        AbortOrCollectOutputs(job);
                        return;
                    }
                }
                else
                {
                    return;
                }
            }
            else
            {
                NavigateTo(root, () => { TryAcquireReachableIngredients(uncarried, out _); }, () =>
                {
                    AutoBuildCoordinator.MarkEntityUnreachableForBot(character.ID, root.ID, Timing.TotalTimeUnpaused);
                    AbortOrCollectOutputs(job);
                });
                return;
            }
        }

        if (!IsWithinReach(machineItem))
        {
            NavigateTo(machineItem, null, () =>
            {
                AutoBuildCoordinator.MarkEntityUnreachableForBot(character.ID, machineItem.ID, Timing.TotalTimeUnpaused);
                AbortOrCollectOutputs(job);
            });
            return;
        }

        EnsureOutpostDeconSnapshot(job, decon, isOutpostDecon);

        int loaded = 0;
        for (int i = 0; i < carried.Count; i++)
        {
            var item = carried[i];
            if (EnsureContainerSpaceFor(decon.InputContainer, item, job.TargetDeconstructItemIds) &&
                decon.InputContainer.Inventory.TryPutItem(item, character, createNetworkEvent: true))
            {
                loaded++;
            }
            else
            {
                break;
            }
        }

        if (loaded == 0 && !anyInDeconInput)
        {
            AbortOrCollectOutputs(job);
            return;
        }

        decon.SetActive(true, character, createNetworkEvent: true);
        _needBothHands = false;

        bool moreCarriedLeft = loaded < carried.Count;
        if (isOutpostDecon || moreCarriedLeft)
        {
            // Stay at deconstructor to feed overflow items and/or haul outpost outputs back onto the player's sub.
            job.Phase = AutoBuildJobPhase.WaitingForDeconstructor;
            return;
        }

        (character.AIController as HumanAIController)?.ReequipUnequipped();
        AutoBuildCoordinator.CompleteJob(job.Id);
        ClearJob();
    }

    private void ActWaitForDeconstructor(AutoBuildJob job)
    {
        var machineItem = Entity.FindEntityByID(job.MachineItemId) as Item;
        var decon = machineItem?.GetComponent<Deconstructor>();
        if (decon == null || machineItem!.Removed)
        {
            AbortOrCollectOutputs(job);
            return;
        }

        if (!IsWithinReach(machineItem))
        {
            NavigateTo(machineItem, null, () => AbortOrCollectOutputs(job));
            return;
        }

        var allowedSubs = AutoBuildHelpers.GetAllowedSubmarines(character.TeamID);
        bool isOutpostDecon = machineItem.Submarine != null && !allowedSubs.Contains(machineItem.Submarine);

        // Harvest newly produced outputs continuously into bot inventory (replacing freed input slots!)
        // so OutputContainer never backs up during multi-item batches.
        if (isOutpostDecon)
        {
            double now = Timing.TotalTimeUnpaused;
            foreach (var outItem in decon.OutputContainer.Inventory.AllItemsMod)
            {
                if (outItem == null || outItem.Removed || outItem.Illegitimate) { continue; }
                if (job.PreExistingDeconOutputIds.Contains(outItem.ID)) { continue; }
                if (!job.ProducedItemIds.Contains(outItem.ID))
                {
                    job.ProducedItemIds.Add(outItem.ID);
                    AutoBuildCoordinator.Reservations.TryReserveItem(outItem.ID, job.Id, character.ID, now);
                }
            }
            PullProducedItemsFromContainer(job, decon.OutputContainer.Inventory);
        }

        // Feed any remaining carried excess items into newly freed InputContainer slots.
        bool anyCarriedRemaining = false;
        bool anyInDeconInput = false;
        for (int i = job.TargetDeconstructItemIds.Count - 1; i >= 0; i--)
        {
            if (Entity.FindEntityByID(job.TargetDeconstructItemIds[i]) is not Item tItem || tItem.Removed)
            {
                job.TargetDeconstructItemIds.RemoveAt(i);
                continue;
            }

            if (tItem.ParentInventory == decon.InputContainer.Inventory)
            {
                anyInDeconInput = true;
            }
            else if (tItem.GetRootInventoryOwner() == character)
            {
                if (EnsureContainerSpaceFor(decon.InputContainer, tItem, job.TargetDeconstructItemIds) &&
                    decon.InputContainer.Inventory.TryPutItem(tItem, character, createNetworkEvent: true))
                {
                    anyInDeconInput = true;
                }
                else
                {
                    anyCarriedRemaining = true;
                }
            }
        }

        if (anyInDeconInput && !decon.IsActive)
        {
            decon.SetActive(true, character, createNetworkEvent: true);
        }

        if (decon.IsActive || anyCarriedRemaining || anyInDeconInput)
        {
            character.AIController.SteeringManager.Reset();
            return;
        }

        // All items finished deconstructing! Do one final harvest on outpost deconstructors.
        if (isOutpostDecon)
        {
            double now = Timing.TotalTimeUnpaused;
            foreach (var outItem in decon.OutputContainer.Inventory.AllItemsMod)
            {
                if (outItem == null || outItem.Removed || outItem.Illegitimate) { continue; }
                if (job.PreExistingDeconOutputIds.Contains(outItem.ID)) { continue; }
                if (!job.ProducedItemIds.Contains(outItem.ID))
                {
                    job.ProducedItemIds.Add(outItem.ID);
                    AutoBuildCoordinator.Reservations.TryReserveItem(outItem.ID, job.Id, character.ID, now);
                }
            }
            PullProducedItemsFromContainer(job, decon.OutputContainer.Inventory);
        }

        if (job.ProducedItemIds.Count > 0)
        {
            job.Phase = AutoBuildJobPhase.CollectingOutput;
            _findContainerIndex = 0;
            _targetStoreContainer = null;
            _ignoredContainers.Clear();
            return;
        }

        (character.AIController as HumanAIController)?.ReequipUnequipped();
        AutoBuildCoordinator.CompleteJob(job.Id);
        ClearJob();
    }

    private static void EnsureOutpostDeconSnapshot(AutoBuildJob job, Deconstructor decon, bool isOutpostDecon)
    {
        if (!isOutpostDecon || job.PreExistingDeconSnapshotTaken) { return; }
        job.PreExistingDeconSnapshotTaken = true;
        job.PreExistingDeconOutputIds.Clear();
        foreach (var existingOut in decon.OutputContainer.Inventory.AllItemsMod)
        {
            if (existingOut != null && !existingOut.Removed)
            {
                job.PreExistingDeconOutputIds.Add(existingOut.ID);
            }
        }
    }

    private void PullProducedItemsFromContainer(AutoBuildJob job, Inventory containerInventory)
    {
        if (containerInventory == null) { return; }
        for (int i = 0; i < job.ProducedItemIds.Count; i++)
        {
            if (Entity.FindEntityByID(job.ProducedItemIds[i]) is Item outItem &&
                !outItem.Removed &&
                outItem.ParentInventory == containerInventory)
            {
                TryAcquireItem(outItem);
            }
        }
    }

    private int GrabAllReachableProducedItems(AutoBuildJob job)
    {
        int grabbed = 0;
        for (int i = 0; i < job.ProducedItemIds.Count; i++)
        {
            if (Entity.FindEntityByID(job.ProducedItemIds[i]) is not Item outItem || outItem.Removed) { continue; }
            if (outItem.GetRootInventoryOwner() == character) { continue; }

            Entity root = outItem.GetRootInventoryOwner() ?? outItem;
            if (!IsWithinReach(root)) { continue; }

            bool twoHanded = RequiresTwoHands(outItem);
            if (twoHanded && grabbed > 0) { break; }

            if (TryAcquireItem(outItem))
            {
                grabbed++;
                if (twoHanded)
                {
                    _needBothHands = true;
                    break;
                }
            }
            else
            {
                break;
            }
        }
        return grabbed;
    }

    private bool HasFreeCarrySpaceFor(Item item)
    {
        if (item == null || item.Removed || character.Inventory == null) { return false; }

        if (RequiresTwoHands(item))
        {
            return character.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == null &&
                   character.Inventory.GetItemInLimbSlot(InvSlotType.RightHand) == null;
        }

        if (character.Inventory.CanBePut(item))
        {
            return true;
        }

        var bag = character.Inventory.GetItemInLimbSlot(InvSlotType.Bag);
        return bag?.OwnInventory != null && bag.OwnInventory.CanBePut(item);
    }

    private void AbortOrCollectOutputs(AutoBuildJob job)
    {
        if (job.ProducedItemIds.Count > 0)
        {
            job.Phase = AutoBuildJobPhase.CollectingOutput;
            _findContainerIndex = 0;
            _targetStoreContainer = null;
            _ignoredContainers.Clear();
            return;
        }
        AbortJob(job);
    }

    private bool EnsureContainerSpaceFor(ItemContainer container, Item itemToPut, List<ushort> protectedIds)
    {
        if (container?.Inventory == null) { return false; }
        if (container.Inventory.CanBePut(itemToPut)) { return true; }
        if (AutoBuildHelpers.IsSelectedByPlayer(container.Item)) { return false; }

        var existing = new List<Item>(container.Inventory.AllItemsMod);
        for (int i = existing.Count - 1; i >= 0; i--)
        {
            var item = existing[i];
            if (item == null || item.Removed || item.Illegitimate) { continue; }
            if (protectedIds.Contains(item.ID)) { continue; }
            if (AutoBuildCoordinator.Reservations.IsItemReservedByAnyJob(item.ID, Timing.TotalTimeUnpaused)) { continue; }

            item.Drop(character, createNetworkEvent: true);
            if (container.Inventory.CanBePut(itemToPut))
            {
                return true;
            }
        }

        return container.Inventory.CanBePut(itemToPut);
    }

    private bool TryAcquireItem(Item item)
    {
        if (item == null || item.Removed || character.Inventory == null) { return false; }

        if (RequiresTwoHands(item))
        {
            StowOrDropNonProtectedHeldItems();
            if (character.Inventory.TryPutItem(item, character, new[] { InvSlotType.LeftHand | InvSlotType.RightHand }, createNetworkEvent: true))
            {
                return true;
            }
        }

        if (character.Inventory.TryPutItem(item, character, new[] { InvSlotType.Any, InvSlotType.LeftHand, InvSlotType.RightHand }, createNetworkEvent: true))
        {
            return true;
        }

        var bag = character.Inventory.GetItemInLimbSlot(InvSlotType.Bag);
        if (bag?.OwnInventory != null && bag.OwnInventory.TryPutItem(item, character, createNetworkEvent: true))
        {
            return true;
        }

        return false;
    }

    private void StowOrDropNonProtectedHeldItems()
    {
        foreach (var held in character.HeldItems)
        {
            if (held == null || held.Removed) { continue; }
            if (character.Inventory.TryPutItem(held, character, new[] { InvSlotType.Any }, createNetworkEvent: true))
            {
                continue;
            }

            var bag = character.Inventory.GetItemInLimbSlot(InvSlotType.Bag);
            if (bag?.OwnInventory != null && bag.OwnInventory.TryPutItem(held, character, createNetworkEvent: true))
            {
                continue;
            }

            if (!LoadoutCoordinator.IsItemProtectedByLoadout(character, held))
            {
                held.Drop(character, createNetworkEvent: true);
            }
        }
    }

    private static bool RequiresTwoHands(Item item)
    {
        bool hasTwoHanded = false;
        foreach (var allowed in item.AllowedSlots)
        {
            if (allowed == InvSlotType.Any)
            {
                return false;
            }
            if (allowed == (InvSlotType.LeftHand | InvSlotType.RightHand))
            {
                hasTwoHanded = true;
            }
        }
        return hasTwoHanded;
    }

    private void NavigateTo(Entity target, Action? onCompleted, Action? onAbandon)
    {
        TryAddSubObjective(
            ref _goToObjective,
            constructor: () => new AIObjectiveGoTo(target, character, objectiveManager, getDivingGearIfNeeded: false)
            {
                AllowGoingOutside = false,
                SpeakIfFails = false,
                CloseEnough = AIObjectiveGetItem.DefaultReach,
                ExtraNodeFilter = node =>
                    node.Waypoint?.CurrentHull == null ||
                    (!LoadoutHelpers.IsHullHazardous(node.Waypoint.CurrentHull, character) &&
                     !LoadoutHelpers.HullHasEnemy(node.Waypoint.CurrentHull, character))
            },
            onCompleted: () =>
            {
                _goToObjective = null;
                onCompleted?.Invoke();
            },
            onAbandon: () =>
            {
                _goToObjective = null;
                onAbandon?.Invoke();
            });
    }

    private void AbortJob(AutoBuildJob job)
    {
        AutoBuildCoordinator.CancelJob(job.Id, cancelFabricatorIfActive: false);
        ClearJob();
    }

    private bool IsWithinReach(Entity target)
    {
        if (target == null || target.Removed) { return false; }
        if (target is Item targetItem && character.CanInteractWith(targetItem))
        {
            return true;
        }
        return Vector2.Distance(character.WorldPosition, target.WorldPosition) <= AIObjectiveGetItem.MaxReach;
    }

    private static Fabricator? GetFabricator(ushort itemId) =>
        Entity.FindEntityByID(itemId) is Item item && !item.Removed
            ? item.GetComponent<Fabricator>()
            : null;
}
