using System;
using System.Collections.Generic;
using System.Linq;
using ImprovedBots.Core.LootCorpses;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace ImprovedBots.LootCorpses;

/// <summary>
/// AI objective driving the Loot Corpses mission: outbound navigation to corpses,
/// 3-tier stack-preferring looting, safe return to sub, dry-hull diving suit stowing,
/// and dropping tracked loot on the floor.
/// </summary>
public sealed class LootCorpsesObjective : AIObjective
{
    private const float RecheckIntervalSeconds = 1.0f;
    private const float StuckTimeoutSeconds = 12.0f;
    private const float StuckProgressThreshold = 40.0f;
    private const int MaxCorpseGoToAttempts = 3;
    private const int MaxDryHullAttempts = 3;

    public override Identifier Identifier { get; set; } = "improvedbots.lootcorpses".ToIdentifier();
    public override bool ForceRun => true;
    public override bool AllowMultipleInstances => false;
    protected override bool AllowOutsideSubmarine => true;
    protected override bool AllowInAnySub => true;

    public override bool KeepDivingGearOn => Phase is
        LootCorpsesPhase.SelectingCorpse or
        LootCorpsesPhase.GoingToCorpse or
        LootCorpsesPhase.LootingCorpse or
        LootCorpsesPhase.ReturningToSub or
        LootCorpsesPhase.MovingToDryHull or
        LootCorpsesPhase.StowingDivingSuit;

    public bool IsOutsideLootingPhase => Phase is
        LootCorpsesPhase.SelectingCorpse or
        LootCorpsesPhase.GoingToCorpse or
        LootCorpsesPhase.LootingCorpse or
        LootCorpsesPhase.ReturningToSub;

    public LootCorpsesPhase Phase { get; private set; } = LootCorpsesPhase.SelectingCorpse;
    public string LastTransitionReason { get; private set; } = string.Empty;

    private Submarine? _homeSub;
    private readonly Character? _issuer;
    private Character? _targetCorpse;
    private readonly HashSet<ushort> _lootedItemIds = new();
    private readonly HashSet<ushort> _skippedCorpseIds = new();
    private readonly Dictionary<ushort, int> _corpseAttempts = new();

    private AIObjectiveGoTo? _goToObjective;
    private AIObjective? _returnObjective;
    private AIObjectiveMoveItem? _stowSuitObjective;

    private float _recheckTimer;
    private float _stuckTimer;
    private float _retryGoToCooldown;
    private int _dryHullAttempts;
    private Vector2 _lastProgressPos;
    private bool _selectedCorpseOnArrival;
    private bool _usingOutsideDirectSwim;

    private void TransitionTo(LootCorpsesPhase next, string reason)
    {
        LastTransitionReason = reason;
        Phase = next;
    }

    public LootCorpsesObjective(
        Character character,
        Character? issuer,
        Submarine? homeSub,
        AIObjectiveManager objectiveManager,
        float priorityModifier = 1f)
        : base(character, objectiveManager, priorityModifier)
    {
        _issuer = issuer;
        _homeSub = homeSub;
        _lastProgressPos = character.WorldPosition;
        AbandonIfDisallowed = false;
        AbandonWhenCannotCompleteSubObjectives = false;
    }

    protected override float GetPriority()
    {
        if (!IsAllowed ||
            Phase is LootCorpsesPhase.Completed or LootCorpsesPhase.Aborted ||
            character.Removed ||
            character.IsDead ||
            character.IsPlayer)
        {
            return 0f;
        }

        return AIObjectiveManager.HighestOrderPriority + 1f;
    }

    protected override bool CheckObjectiveState() =>
        Phase is LootCorpsesPhase.Completed or LootCorpsesPhase.Aborted;

    public void Recall()
    {
        if (Phase is LootCorpsesPhase.Completed or LootCorpsesPhase.Aborted)
        {
            return;
        }

        ReleaseCurrentCorpseReservation();
        RemoveSubObjective(ref _goToObjective);
        _targetCorpse = null;

        if (Phase is LootCorpsesPhase.ReturningToSub or
            LootCorpsesPhase.MovingToDryHull or
            LootCorpsesPhase.StowingDivingSuit or
            LootCorpsesPhase.DroppingLoot)
        {
            return;
        }

        character.Speak(
            Localization.Get("improvedbots.lootcorpses.chat.recalled", "Returning to the sub."),
            identifier: "improvedbots.lootcorpses.recalled".ToIdentifier(),
            minDurationBetweenSimilar: 3f);

        _homeSub ??= LootCorpsesHelpers.ResolveHomeSub(character, out _);
        if (character.CurrentHull != null && _homeSub != null && character.Submarine == _homeSub)
        {
            if (_lootedItemIds.Count > 0 ||
                LootCorpsesHelpers.HasRemovableDivingSuit(character))
            {
                Phase = LootCorpsesPhase.MovingToDryHull;
            }
            else
            {
                FinishMission(LootCorpsesPhase.Aborted);
            }
        }
        else
        {
            Phase = LootCorpsesPhase.ReturningToSub;
        }
    }

    public void CancelImmediately()
    {
        ReleaseCurrentCorpseReservation();
        RemoveSubObjective(ref _goToObjective);
        RemoveSubObjective(ref _returnObjective);
        RemoveSubObjective(ref _stowSuitObjective);
        _targetCorpse = null;
        FinishMission(LootCorpsesPhase.Aborted);
    }

    protected override void Act(float deltaTime)
    {
        switch (Phase)
        {
            case LootCorpsesPhase.SelectingCorpse:
                ActSelectingCorpse();
                break;
            case LootCorpsesPhase.GoingToCorpse:
                ActGoingToCorpse(deltaTime);
                break;
            case LootCorpsesPhase.LootingCorpse:
                ActLootingCorpse();
                break;
            case LootCorpsesPhase.ReturningToSub:
                ActReturningToSub();
                break;
            case LootCorpsesPhase.MovingToDryHull:
                ActMovingToDryHull();
                break;
            case LootCorpsesPhase.StowingDivingSuit:
                ActStowingDivingSuit();
                break;
            case LootCorpsesPhase.DroppingLoot:
                ActDroppingLoot();
                break;
        }
    }

    private void ActSelectingCorpse()
    {
        _homeSub = LootCorpsesHelpers.ResolveHomeSub(character, out var allowedSubs);
        if (_homeSub == null)
        {
            FinishMission(LootCorpsesPhase.Aborted);
            return;
        }

        if (character.CurrentHull == null && LootCorpsesHelpers.IsLowOxygenOrHealth(character))
        {
            TransitionTo(LootCorpsesPhase.ReturningToSub, "low_o2_or_health");
            return;
        }

        double now = Timing.TotalTimeUnpaused;
        LootCorpsesCoordinator.Reservations.PruneExpired(now);

        var bounds = LootCorpsesHelpers.GetSubWorldBounds(_homeSub);
        var snapshots = LootCorpsesHelpers.GatherCorpseSnapshots(character, allowedSubs, out var corpseById);
        var chosen = CorpseTargetSelector.SelectNearest(
            snapshots,
            character.WorldPosition.X,
            character.WorldPosition.Y,
            bounds,
            LootCorpsesSettings.RangeDisplayUnits,
            character.ID,
            LootCorpsesCoordinator.Reservations,
            _skippedCorpseIds,
            now);

        if (chosen.HasValue &&
            corpseById.TryGetValue(chosen.Value.CharacterId, out var corpse) &&
            LootCorpsesCoordinator.Reservations.TryReserve(corpse.ID, character.ID, now))
        {
            _targetCorpse = corpse;
            _recheckTimer = RecheckIntervalSeconds;
            _stuckTimer = 0f;
            _lastProgressPos = character.WorldPosition;
            _selectedCorpseOnArrival = false;
            _usingOutsideDirectSwim = false;
            TransitionTo(LootCorpsesPhase.GoingToCorpse, "selected_corpse");
            return;
        }

        if (character.CurrentHull != null && allowedSubs.Contains(character.Submarine!))
        {
            if (_lootedItemIds.Count > 0 ||
                LootCorpsesHelpers.HasRemovableDivingSuit(character))
            {
                TransitionTo(LootCorpsesPhase.MovingToDryHull, "no_more_corpses_inside");
            }
            else
            {
                LastTransitionReason = "no_more_corpses_done";
                FinishMission(LootCorpsesPhase.Completed);
            }
        }
        else
        {
            TransitionTo(LootCorpsesPhase.ReturningToSub, "no_more_corpses_outside");
        }
    }

    private void ActGoingToCorpse(float deltaTime)
    {
        if (_targetCorpse == null || _targetCorpse.Removed)
        {
            ReleaseCurrentCorpseReservation();
            RemoveSubObjective(ref _goToObjective);
            TransitionTo(LootCorpsesPhase.SelectingCorpse, "target_removed");
            return;
        }

        _recheckTimer -= deltaTime;
        if (_recheckTimer <= 0f)
        {
            _recheckTimer = RecheckIntervalSeconds;
            double now = Timing.TotalTimeUnpaused;
            LootCorpsesCoordinator.Reservations.Renew(_targetCorpse.ID, character.ID, now);

            if (character.CurrentHull == null && LootCorpsesHelpers.IsLowOxygenOrHealth(character))
            {
                ReleaseCurrentCorpseReservation();
                RemoveSubObjective(ref _goToObjective);
                _targetCorpse = null;
                TransitionTo(LootCorpsesPhase.ReturningToSub, "low_o2_or_health");
                return;
            }

            _homeSub = LootCorpsesHelpers.ResolveHomeSub(character, out var allowedSubs);
            if (_homeSub == null || !LootCorpsesHelpers.IsEligibleCorpseCharacter(_targetCorpse, character, allowedSubs))
            {
                ReleaseCurrentCorpseReservation();
                RemoveSubObjective(ref _goToObjective);
                _targetCorpse = null;
                TransitionTo(LootCorpsesPhase.SelectingCorpse, "target_ineligible");
                return;
            }

            var bounds = LootCorpsesHelpers.GetSubWorldBounds(_homeSub);
            float hysteresisDisplay = LootCorpsesConfig.ActiveTargetHysteresisMeters * LootCorpsesConfig.DisplayUnitsPerMeter;
            var snapshot = new CorpseCandidateSnapshot(
                _targetCorpse.ID,
                _targetCorpse.WorldPosition.X,
                _targetCorpse.WorldPosition.Y,
                LootCorpsesHelpers.EnumerateLootableCorpseItems(_targetCorpse, character).Count > 0,
                IsFriendlyCrewOrOutpostNpc: false,
                IsInAllowedSubOrOutpost: false);

            if (!CorpseTargetSelector.IsStillValidActiveTarget(
                    in snapshot,
                    bounds,
                    LootCorpsesSettings.RangeDisplayUnits,
                    hysteresisDisplay,
                    character.ID,
                    LootCorpsesCoordinator.Reservations,
                    now))
            {
                ReleaseCurrentCorpseReservation();
                RemoveSubObjective(ref _goToObjective);
                _targetCorpse = null;
                TransitionTo(LootCorpsesPhase.SelectingCorpse, "target_out_of_range_or_empty");
                return;
            }
        }

        float reach = Math.Max(
            AIObjectiveGetItem.DefaultReach,
            ConvertUnits.ToDisplayUnits(_targetCorpse.AnimController.Collider.GetMaxExtent()) + 40f);

        if (character.CurrentHull == null)
        {
            float reachSq = reach * reach;
            bool closeToCorpse =
                Vector2.DistanceSquared(character.WorldPosition, _targetCorpse.WorldPosition) <= reachSq ||
                Vector2.DistanceSquared(character.WorldPosition, _targetCorpse.AnimController.MainLimb.WorldPosition) <= reachSq;
            if (closeToCorpse && character.CanSeeTarget(_targetCorpse))
            {
                RemoveSubObjective(ref _goToObjective);
                character.SelectCharacter(_targetCorpse);
                character.DeselectCharacter();
                _selectedCorpseOnArrival = true;
                TransitionTo(LootCorpsesPhase.LootingCorpse, "direct_swim_arrived");
                return;
            }
        }

        if (character.CurrentHull == null && _goToObjective != null)
        {
            float movedSq = Vector2.DistanceSquared(character.WorldPosition, _lastProgressPos);
            if (movedSq >= StuckProgressThreshold * StuckProgressThreshold)
            {
                _lastProgressPos = character.WorldPosition;
                _stuckTimer = 0f;
            }
            else
            {
                _stuckTimer += deltaTime;
                if (_stuckTimer >= StuckTimeoutSeconds)
                {
                    _skippedCorpseIds.Add(_targetCorpse.ID);
                    ReleaseCurrentCorpseReservation();
                    RemoveSubObjective(ref _goToObjective);
                    _targetCorpse = null;
                    TransitionTo(LootCorpsesPhase.SelectingCorpse, "stuck_timeout");
                    return;
                }
            }
        }

        if (_retryGoToCooldown > 0f)
        {
            _retryGoToCooldown -= deltaTime;
            return;
        }

        if (_goToObjective == null)
        {
            var corpse = _targetCorpse;
            bool directSwim = _usingOutsideDirectSwim;

            TryAddSubObjective(
                ref _goToObjective,
                () => new AIObjectiveGoTo(
                    corpse,
                    character,
                    objectiveManager,
                    repeat: directSwim,
                    getDivingGearIfNeeded: true,
                    minimumCloseEnoughDistance: reach)
                {
                    AllowGoingOutside = true,
                    IgnoreIfTargetDead = false,
                    UsePathingOutside = true,
                    SpeakIfFails = false
                },
                onCompleted: () =>
                {
                    RemoveSubObjective(ref _goToObjective);
                    if (_targetCorpse != null && !_targetCorpse.Removed)
                    {
                        character.SelectCharacter(_targetCorpse);
                        character.DeselectCharacter();
                    }
                    _selectedCorpseOnArrival = true;
                    TransitionTo(LootCorpsesPhase.LootingCorpse, "goto_completed");
                },
                onAbandon: () =>
                {
                    RemoveSubObjective(ref _goToObjective);
                    _homeSub = LootCorpsesHelpers.ResolveHomeSub(character, out var allowedSubs);
                    bool insideHomeSub = character.CurrentHull != null &&
                                         character.Submarine != null &&
                                         allowedSubs.Contains(character.Submarine);
                    bool lacksDivingSuit = !character.IsImmuneToPressure &&
                                           !HumanAIController.HasDivingSuit(character, AIObjectiveFindDivingGear.GetMinOxygen(character), requireSuitablePressureProtection: false);

                    if (insideHomeSub && lacksDivingSuit)
                    {
                        character.Speak(
                            Localization.Get("improvedbots.lootcorpses.chat.nodivinggear", "Cannot go outside to loot without a diving suit and oxygen."),
                            identifier: "improvedbots.lootcorpses.nodivinggear".ToIdentifier(),
                            minDurationBetweenSimilar: 10f);
                        ReleaseCurrentCorpseReservation();
                        _targetCorpse = null;
                        LastTransitionReason = "goto_abandoned_no_suit";
                        FinishMission(LootCorpsesPhase.Aborted);
                        return;
                    }

                    if (character.CurrentHull == null && !_usingOutsideDirectSwim)
                    {
                        _usingOutsideDirectSwim = true;
                        _stuckTimer = 0f;
                        _lastProgressPos = character.WorldPosition;
                        return;
                    }

                    if (_targetCorpse != null)
                    {
                        int attempts = _corpseAttempts.TryGetValue(_targetCorpse.ID, out int prev) ? prev + 1 : 1;
                        _corpseAttempts[_targetCorpse.ID] = attempts;

                        if (attempts < MaxCorpseGoToAttempts)
                        {
                            _retryGoToCooldown = 0.5f;
                            return;
                        }

                        _skippedCorpseIds.Add(_targetCorpse.ID);
                    }
                    ReleaseCurrentCorpseReservation();
                    _targetCorpse = null;
                    TransitionTo(LootCorpsesPhase.SelectingCorpse, "goto_abandoned_max_attempts");
                });
        }
    }

    private void ActLootingCorpse()
    {
        if (_targetCorpse == null || _targetCorpse.Removed)
        {
            ReleaseCurrentCorpseReservation();
            _targetCorpse = null;
            TransitionTo(LootCorpsesPhase.SelectingCorpse, "target_removed");
            return;
        }

        if (!_selectedCorpseOnArrival)
        {
            character.SelectCharacter(_targetCorpse);
            character.DeselectCharacter();
            _selectedCorpseOnArrival = true;
            return; // Allow 1 tick for any OnLootCharacter talent spawns to materialize.
        }

        var rawItems = LootCorpsesHelpers.EnumerateLootableCorpseItems(_targetCorpse, character);
        var candidateItems = LootCorpsesHelpers.ToCandidateItems(rawItems);
        var botSlots = LootCorpsesHelpers.BuildBotSlotSnapshots(character, rawItems, out var containerMap);
        var plan = LootItemSelector.PlanLooting(candidateItems, botSlots);

        var itemById = new Dictionary<ushort, Item>(rawItems.Count);
        for (int i = 0; i < rawItems.Count; i++)
        {
            itemById[rawItems[i].ID] = rawItems[i];
        }

        for (int i = 0; i < plan.Placements.Count; i++)
        {
            var placement = plan.Placements[i];
            if (!itemById.TryGetValue(placement.ItemId, out var item)) { continue; }

            if (LootCorpsesHelpers.TryExecuteTransfer(character, item, placement, containerMap))
            {
                _lootedItemIds.Add(item.ID);
                LootCorpsesCoordinator.RegisterTrackedLootItem(item.ID);
            }
        }

        ReleaseCurrentCorpseReservation();
        _targetCorpse = null;

        if (plan.RanOutOfSpace)
        {
            character.Speak(
                Localization.Get("improvedbots.lootcorpses.chat.inventoryfull", "Inventory full, returning to the sub."),
                identifier: "improvedbots.lootcorpses.inventoryfull".ToIdentifier(),
                minDurationBetweenSimilar: 5f);
            TransitionTo(LootCorpsesPhase.ReturningToSub, "inventory_full");
            return;
        }

        TransitionTo(LootCorpsesPhase.SelectingCorpse, "corpse_emptied");
    }

    private void ActReturningToSub()
    {
        _homeSub = LootCorpsesHelpers.ResolveHomeSub(character, out var allowedSubs);
        if (character.CurrentHull != null &&
            character.Submarine != null &&
            allowedSubs.Contains(character.Submarine))
        {
            RemoveSubObjective(ref _returnObjective);
            _dryHullAttempts = 0;
            TransitionTo(LootCorpsesPhase.MovingToDryHull, "returned_to_sub");
            return;
        }

        if (_returnObjective == null)
        {
            var targetSub = _homeSub;
            TryAddSubObjective(
                ref _returnObjective,
                () => CreateReturnObjective(targetSub),
                onCompleted: () =>
                {
                    RemoveSubObjective(ref _returnObjective);
                    _dryHullAttempts = 0;
                    TransitionTo(LootCorpsesPhase.MovingToDryHull, "returned_to_sub");
                },
                onAbandon: () =>
                {
                    RemoveSubObjective(ref _returnObjective);
                });
        }
    }

    private AIObjective CreateReturnObjective(Submarine? preferredTarget)
    {
        var returnType = typeof(AIObjective).Assembly.GetType("Barotrauma.AIObjectiveReturn")
            ?? throw new InvalidOperationException("Barotrauma.AIObjectiveReturn type not found.");

        return (AIObjective)Activator.CreateInstance(
            returnType,
            character,
            _issuer,
            objectiveManager,
            1.0f,
            preferredTarget,
            null)!;
    }

    private void ActMovingToDryHull()
    {
        _homeSub = LootCorpsesHelpers.ResolveHomeSub(character, out var allowedSubs);
        if (character.CurrentHull == null || character.Submarine == null || !allowedSubs.Contains(character.Submarine))
        {
            RemoveSubObjective(ref _goToObjective);
            Phase = LootCorpsesPhase.ReturningToSub;
            return;
        }

        if (LootCorpsesHelpers.IsDrySafeHull(character.CurrentHull, character))
        {
            RemoveSubObjective(ref _goToObjective);
            TransitionTo(LootCorpsesPhase.StowingDivingSuit, "in_dry_hull");
            return;
        }

        if (_goToObjective == null)
        {
            Hull? dryHull = LootCorpsesHelpers.FindNearestDrySafeInteriorHull(character, character.Submarine);
            if (dryHull == null || dryHull == character.CurrentHull)
            {
                TransitionTo(LootCorpsesPhase.StowingDivingSuit, "no_other_dry_hull");
                return;
            }

            TryAddSubObjective(
                ref _goToObjective,
                () => new AIObjectiveGoTo(dryHull, character, objectiveManager, getDivingGearIfNeeded: false)
                {
                    AllowGoingOutside = false,
                    SpeakIfFails = false
                },
                onCompleted: () =>
                {
                    RemoveSubObjective(ref _goToObjective);
                    TransitionTo(LootCorpsesPhase.StowingDivingSuit, "arrived_dry_hull");
                },
                onAbandon: () =>
                {
                    RemoveSubObjective(ref _goToObjective);
                    _dryHullAttempts++;
                    if (_dryHullAttempts >= MaxDryHullAttempts)
                    {
                        TransitionTo(LootCorpsesPhase.StowingDivingSuit, "dry_hull_abandoned");
                    }
                });
        }
    }

    private void ActStowingDivingSuit()
    {
        _homeSub = LootCorpsesHelpers.ResolveHomeSub(character, out var allowedSubs);
        if (!LootCorpsesHelpers.HasRemovableDivingSuit(character))
        {
            RemoveSubObjective(ref _stowSuitObjective);
            TransitionTo(LootCorpsesPhase.DroppingLoot, "no_removable_suit");
            return;
        }

        Item? divingSuit = character.Inventory?.FindEquippedItemByTag(Tags.HeavyDivingGear);
        if (divingSuit == null)
        {
            RemoveSubObjective(ref _stowSuitObjective);
            TransitionTo(LootCorpsesPhase.DroppingLoot, "no_suit_found");
            return;
        }

        if (_stowSuitObjective == null)
        {
            Item? locker = LootCorpsesHelpers.FindDivingSuitLocker(character, divingSuit, allowedSubs);
            var lockerContainer = locker?.GetComponent<ItemContainer>();
            if (lockerContainer == null)
            {
                if (LootCorpsesHelpers.ShouldRemoveDivingSuit(character, character.CurrentHull, out _))
                {
                    divingSuit.Drop(character);
                    HumanAIController.ReequipUnequipped();
                }
                TransitionTo(LootCorpsesPhase.DroppingLoot, "suit_dropped_no_locker");
                return;
            }

            TryAddSubObjective(
                ref _stowSuitObjective,
                () => new AIObjectiveMoveItem(character, divingSuit, objectiveManager, targetContainer: lockerContainer)
                {
                    DropIfFails = false,
                    AllowToFindDivingGear = false
                },
                onCompleted: () =>
                {
                    RemoveSubObjective(ref _stowSuitObjective);
                    HumanAIController.ReequipUnequipped();
                    TransitionTo(LootCorpsesPhase.DroppingLoot, "suit_stowed");
                },
                onAbandon: () =>
                {
                    RemoveSubObjective(ref _stowSuitObjective);
                    if (divingSuit != null && !divingSuit.Removed &&
                        character.HasEquippedItem(divingSuit) &&
                        LootCorpsesHelpers.ShouldRemoveDivingSuit(character, character.CurrentHull, out _))
                    {
                        divingSuit.Drop(character);
                    }
                    HumanAIController.ReequipUnequipped();
                    TransitionTo(LootCorpsesPhase.DroppingLoot, "suit_stow_abandoned");
                });
        }
    }

    private void ActDroppingLoot()
    {
        bool droppedAny = false;
        if (character.Inventory != null && _lootedItemIds.Count > 0)
        {
            var toDrop = character.Inventory
                .FindAllItems(it => it != null && !it.Removed && _lootedItemIds.Contains(it.ID), recursive: true)
                .ToList();

            for (int i = 0; i < toDrop.Count; i++)
            {
                toDrop[i].Drop(character);
                droppedAny = true;
            }
        }

        if (droppedAny)
        {
            character.Speak(
                Localization.Get("improvedbots.lootcorpses.chat.done", "Dropped off loot from outside."),
                identifier: "improvedbots.lootcorpses.done".ToIdentifier(),
                minDurationBetweenSimilar: 5f);
        }

        FinishMission(LootCorpsesPhase.Completed);
    }

    private void ReleaseCurrentCorpseReservation()
    {
        if (_targetCorpse != null)
        {
            LootCorpsesCoordinator.Reservations.Release(_targetCorpse.ID, character.ID);
        }
        LootCorpsesCoordinator.Reservations.ReleaseAllForBot(character.ID);
    }

    private void FinishMission(LootCorpsesPhase finalPhase)
    {
        Phase = finalPhase;
        IsCompleted = true;
        ReleaseCurrentCorpseReservation();
        LootCorpsesCoordinator.OnMissionFinished(character, _lootedItemIds);
        _lootedItemIds.Clear();
    }

    protected override void OnCompleted()
    {
        ReleaseCurrentCorpseReservation();
        LootCorpsesCoordinator.OnMissionFinished(character, _lootedItemIds);
        base.OnCompleted();
    }

    protected override void OnAbandon()
    {
        ReleaseCurrentCorpseReservation();
        LootCorpsesCoordinator.OnMissionFinished(character, _lootedItemIds);
        base.OnAbandon();
    }

    public override void Reset()
    {
        base.Reset();
        ReleaseCurrentCorpseReservation();
        _goToObjective = null;
        _returnObjective = null;
        _stowSuitObjective = null;
        _targetCorpse = null;
    }
}
