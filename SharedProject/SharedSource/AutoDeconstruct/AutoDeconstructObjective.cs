using System;
using Barotrauma;

namespace ImprovedBots.AutoDeconstruct;

/// <summary>
/// Autonomous low-priority objective that moves a single eligible item
/// (empty ammo box or empty delivery crate) to an onboard deconstructor and starts it.
/// </summary>
public sealed class AutoDeconstructObjective : AIObjective
{
    public override Identifier Identifier { get; set; } = "autodeconstruct".ToIdentifier();

    protected override bool AllowInFriendlySubs => true;
    protected override bool RequireBothHandsAvailable => true;

    public Item TargetItem { get; }

    private readonly Action<ushort, bool>? _onFinished;
    private AIObjectiveDeconstructItem? _deconstructSubObjective;
    private bool _reportedFinish;

    public AutoDeconstructObjective(
        Item targetItem,
        Character character,
        AIObjectiveManager objectiveManager,
        Action<ushort, bool>? onFinished = null,
        float priorityModifier = 1f)
        : base(character, objectiveManager, priorityModifier)
    {
        TargetItem = targetItem ?? throw new ArgumentNullException(nameof(targetItem));
        _onFinished = onFinished;
    }

    protected override float GetPriority()
    {
        if (IsCompleted || Abandon) { return 0f; }
        if (!IsTargetStillValid())
        {
            Abandon = true;
            NotifyFinished(completed: false);
            return 0f;
        }

        return AIObjectiveManager.RunPriority - 1f;
    }

    protected override void Act(float deltaTime)
    {
        if (subObjectives.Count > 0) { return; }

        if (!IsTargetStillValid())
        {
            Abandon = true;
            NotifyFinished(completed: false);
            return;
        }

        TryAddSubObjective(
            ref _deconstructSubObjective,
            constructor: () => new AIObjectiveDeconstructItem(
                TargetItem,
                character,
                objectiveManager,
                priorityModifier: PriorityModifier),
            onCompleted: () =>
            {
                IsCompleted = true;
                RemoveSubObjective(ref _deconstructSubObjective);
                NotifyFinished(completed: true);
            },
            onAbandon: () =>
            {
                Abandon = true;
                RemoveSubObjective(ref _deconstructSubObjective);
                NotifyFinished(completed: false);
            });
    }

    protected override bool CheckObjectiveState()
    {
        if (!IsCompleted && !Abandon && !IsTargetStillValid())
        {
            Abandon = true;
            NotifyFinished(completed: false);
        }

        return !Abandon && IsCompleted;
    }

    public override void OnDeselected()
    {
        base.OnDeselected();
        if (TargetItem != null && !TargetItem.Removed && character.HasItem(TargetItem))
        {
            TargetItem.Drop(character);
        }
    }

    public override void Reset()
    {
        base.Reset();
        _deconstructSubObjective = null;
    }

    private bool IsTargetStillValid()
    {
        if (character == null || character.Removed || character.IsDead || character.IsIncapacitated || !character.IsBot)
        {
            return false;
        }

        if (TargetItem == null || TargetItem.Removed || TargetItem.IgnoreByAI(character))
        {
            return false;
        }

        if (TargetItem.GetRootInventoryOwner() is Character owner && owner != character)
        {
            return false;
        }

        return AutoDeconstructCoordinator.IsItemStillEligible(TargetItem, character);
    }

    private void NotifyFinished(bool completed)
    {
        if (_reportedFinish) { return; }
        _reportedFinish = true;
        _onFinished?.Invoke(TargetItem.ID, completed);
    }
}
