using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ImprovedBots.Core.AutoBuild;

public enum AutoBuildActionKind
{
    Build,
    QualityReplace,
    DeconstructExcess
}

public enum AutoBuildStatusCode
{
    Stocked,
    Building,
    Deconstructing,
    WaitingForBot,
    MissingMaterials,
    NoFabricator,
    NoDeconstructor,
    RecipeLocked,
    RetryCooldown,
    Paused,
    EnemiesAboard
}

public readonly record struct IngredientCandidateSnapshot(
    ushort ItemId,
    string PrefabId,
    int Quality,
    float ConditionPercentage,
    bool IsInTargetFabricatorOrLinked,
    bool IsEmptyContainer,
    float Distance,
    bool IsAvailable,
    int MaxStackSizeChar = 1,
    int MaxStackSizeContainer = 1,
    AutoBuildCarryKind CarryKind = AutoBuildCarryKind.General);

public readonly record struct RecipeRequirementSnapshot(
    IReadOnlyList<string> AcceptablePrefabIds,
    int Amount,
    float MinCondition,
    float MaxCondition,
    bool UseCondition,
    string DisplayLabel);

public readonly record struct StorageItemSnapshot(
    ushort ItemId,
    int Quality,
    float ConditionPercentage,
    bool IsReserved,
    bool CanSafelyDeconstruct);

public readonly record struct MachineSnapshot(
    ushort MachineItemId,
    bool IsFree,
    bool IsDeconstructor,
    int InputCapacity = 5,
    bool IsOutpostMachine = false);

public readonly record struct ActiveJobSnapshot(
    Guid JobId,
    AutoBuildActionKind Kind,
    string PrefabId,
    ushort MachineItemId,
    ushort? AssignedBotId,
    ushort? TargetOldItemId,
    ushort? TargetDeconstructItemId,
    int BatchOutputAmount,
    bool FabricationStarted,
    bool IsPostFabrication = false,
    uint RecipeHash = 0,
    IReadOnlyList<ushort>? TargetDeconstructItemIds = null);

public sealed class EntryEvaluationInput
{
    public required AutoBuildEntry Entry { get; init; }
    public bool IsCraftable { get; init; }
    public bool CanDeconstruct { get; init; }
    public bool SupportsQuality { get; init; }
    public bool RecipeLocked { get; init; }
    public int RecipeBatchAmount { get; init; } = 1;
    public int OutputMaxStackSizeChar { get; init; } = 1;
    public int OutputMaxStackSizeContainer { get; init; } = 1;
    public AutoBuildCarryKind OutputCarryKind { get; init; } = AutoBuildCarryKind.General;
    public IReadOnlyList<DeconstructOutputSpec> DeconstructOutputs { get; init; } = Array.Empty<DeconstructOutputSpec>();
    public int StorageCount { get; init; }
    public int EquippedCount { get; init; }
    public IReadOnlyList<StorageItemSnapshot> StorageItems { get; init; } = Array.Empty<StorageItemSnapshot>();
    public IReadOnlyList<RecipeRequirementSnapshot> Requirements { get; init; } = Array.Empty<RecipeRequirementSnapshot>();
    public IReadOnlyList<ushort> CandidateFabricatorIds { get; init; } = Array.Empty<ushort>();
    public IReadOnlyList<BuilderBotSnapshot> BuilderBots { get; init; } = Array.Empty<BuilderBotSnapshot>();
    public IReadOnlyList<DeconstructorBotSnapshot> DeconstructorBots { get; init; } = Array.Empty<DeconstructorBotSnapshot>();
    public IReadOnlyList<IngredientCandidateSnapshot> IngredientPool { get; init; } = Array.Empty<IngredientCandidateSnapshot>();
}

public sealed record PlannedAutoBuildAction(
    AutoBuildActionKind Kind,
    string PrefabId,
    ushort BotId,
    ushort MachineItemId,
    IReadOnlyList<ushort> IngredientItemIds,
    ushort? TargetOldItemId,
    int TargetOldItemQuality,
    ushort? TargetDeconstructItemId,
    int BotCapabilitySignature,
    uint RecipeHash = 0,
    int CraftsPlanned = 1,
    IReadOnlyList<ushort>? TargetDeconstructItemIds = null);

public sealed record AutoBuildEntryStatus(
    string PrefabId,
    int StorageCount,
    int EquippedCount,
    string? BestBuilderName,
    QualityDistribution? BestBuilderQuality,
    string? BestDeconstructorName,
    AutoBuildStatusCode Status,
    string? StatusArg,
    int BatchAmount,
    uint RecipeHash = 0);

public sealed class AutoBuildPlanInput
{
    public required AutoBuildConfig Config { get; init; }
    public bool EnemiesAboard { get; init; }
    public double NowSeconds { get; init; }
    public IReadOnlyList<EntryEvaluationInput> Entries { get; init; } = Array.Empty<EntryEvaluationInput>();
    public IReadOnlyList<MachineSnapshot> Machines { get; init; } = Array.Empty<MachineSnapshot>();
    public IReadOnlyList<ActiveJobSnapshot> ActiveJobs { get; init; } = Array.Empty<ActiveJobSnapshot>();
    public QualityRetryTracker? RetryTracker { get; init; }
}

public sealed class AutoBuildPlanResult
{
    public List<PlannedAutoBuildAction> Actions { get; } = new();
    public List<Guid> JobIdsToCancel { get; } = new();
    public List<AutoBuildEntryStatus> Statuses { get; } = new();
}

/// <summary>
/// Pure decision engine for Auto-build: validates active jobs for live cancellation,
/// evaluates entries in top-to-bottom priority order, enforces single-best-bot waiting,
/// and plans Build, QualityReplace, and DeconstructExcess actions.
/// </summary>
public static class AutoBuildPlanner
{
    public static AutoBuildPlanResult Evaluate(AutoBuildPlanInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var result = new AutoBuildPlanResult();

        var entriesByKey = new Dictionary<string, EntryEvaluationInput>(StringComparer.OrdinalIgnoreCase);
        var entriesByPrefab = new Dictionary<string, EntryEvaluationInput>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < input.Entries.Count; i++)
        {
            var e = input.Entries[i];
            if (e?.Entry != null && !string.IsNullOrEmpty(e.Entry.PrefabId))
            {
                entriesByKey[e.Entry.EntryKey] = e;
                entriesByPrefab.TryAdd(e.Entry.PrefabId, e);
            }
        }

        // 1. Validate active jobs for live cancellation.
        var cancelledJobIds = new HashSet<Guid>();
        for (int i = 0; i < input.ActiveJobs.Count; i++)
        {
            var job = input.ActiveJobs[i];
            string jobKey = AutoBuildEntry.BuildEntryKey(job.PrefabId, job.RecipeHash);
            if (!entriesByKey.TryGetValue(jobKey, out var eval) &&
                !entriesByPrefab.TryGetValue(job.PrefabId, out eval))
            {
                result.JobIdsToCancel.Add(job.JobId);
                cancelledJobIds.Add(job.JobId);
                continue;
            }

            if (job.IsPostFabrication) { continue; }

            if (job.Kind == AutoBuildActionKind.Build)
            {
                int effectiveCount = eval.StorageCount + (eval.Entry.IncludeEquipped ? eval.EquippedCount : 0);
                if (effectiveCount >= eval.Entry.MinCount)
                {
                    result.JobIdsToCancel.Add(job.JobId);
                    cancelledJobIds.Add(job.JobId);
                }
            }
            else if (job.Kind == AutoBuildActionKind.QualityReplace)
            {
                bool targetStillExists = job.TargetOldItemId.HasValue &&
                    eval.StorageItems.Any(s => s.ItemId == job.TargetOldItemId.Value);
                if (!eval.Entry.ReplaceLowerQuality || !targetStillExists)
                {
                    result.JobIdsToCancel.Add(job.JobId);
                    cancelledJobIds.Add(job.JobId);
                }
            }
        }

        // Track remaining free machines, busy bots, and claimed items across this scan pass.
        var machineById = new Dictionary<ushort, MachineSnapshot>();
        var freeDeconstructors = new List<ushort>();
        for (int i = 0; i < input.Machines.Count; i++)
        {
            var m = input.Machines[i];
            machineById[m.MachineItemId] = m;
            if (m.IsFree && m.IsDeconstructor)
            {
                freeDeconstructors.Add(m.MachineItemId);
            }
        }

        var claimedMachines = new HashSet<ushort>();
        var claimedBots = new HashSet<ushort>();
        var claimedItems = new HashSet<ushort>();

        for (int i = 0; i < input.ActiveJobs.Count; i++)
        {
            var job = input.ActiveJobs[i];
            if (cancelledJobIds.Contains(job.JobId)) { continue; }
            claimedMachines.Add(job.MachineItemId);
            if (job.AssignedBotId.HasValue)
            {
                claimedBots.Add(job.AssignedBotId.Value);
            }
            if (job.TargetOldItemId.HasValue)
            {
                claimedItems.Add(job.TargetOldItemId.Value);
            }
            if (job.TargetDeconstructItemId.HasValue)
            {
                claimedItems.Add(job.TargetDeconstructItemId.Value);
            }
            if (job.TargetDeconstructItemIds != null)
            {
                for (int d = 0; d < job.TargetDeconstructItemIds.Count; d++)
                {
                    claimedItems.Add(job.TargetDeconstructItemIds[d]);
                }
            }
        }

        // 2. Evaluate entries in top-to-bottom priority order.
        for (int i = 0; i < input.Entries.Count; i++)
        {
            var eval = input.Entries[i];
            var entry = eval.Entry;
            string prefabId = entry.PrefabId;
            uint recipeHash = entry.RecipeHash;

            BuilderBotSnapshot? bestBuilder = SelectBestBuilder(eval.BuilderBots);
            DeconstructorBotSnapshot? bestDeconstructor = SelectBestDeconstructor(eval.DeconstructorBots);

            string? bestBuilderName = bestBuilder?.BotName;
            QualityDistribution? bestBuilderQuality = bestBuilder?.Distribution;
            string? bestDeconName = bestDeconstructor?.BotName;

            if (!input.Config.Enabled)
            {
                result.Statuses.Add(new AutoBuildEntryStatus(
                    prefabId, eval.StorageCount, eval.EquippedCount,
                    bestBuilderName, bestBuilderQuality, bestDeconName,
                    AutoBuildStatusCode.Paused, null, eval.RecipeBatchAmount, recipeHash));
                continue;
            }

            if (input.EnemiesAboard)
            {
                result.Statuses.Add(new AutoBuildEntryStatus(
                    prefabId, eval.StorageCount, eval.EquippedCount,
                    bestBuilderName, bestBuilderQuality, bestDeconName,
                    AutoBuildStatusCode.EnemiesAboard, null, eval.RecipeBatchAmount, recipeHash));
                continue;
            }

            int inFlightBuildUnits = 0;
            int inFlightQualityReplace = 0;
            int inFlightDeconstruct = 0;
            ActiveJobSnapshot? activeBuildOrReplaceJob = null;
            ActiveJobSnapshot? activeDeconJob = null;

            for (int j = 0; j < input.ActiveJobs.Count; j++)
            {
                var job = input.ActiveJobs[j];
                if (cancelledJobIds.Contains(job.JobId) ||
                    !string.Equals(job.PrefabId, prefabId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (job.IsPostFabrication) { continue; }

                bool matchesThisRecipe = recipeHash == 0 || job.RecipeHash == 0 || job.RecipeHash == recipeHash;

                if (job.Kind == AutoBuildActionKind.Build)
                {
                    inFlightBuildUnits += Math.Max(1, job.BatchOutputAmount);
                    if (matchesThisRecipe)
                    {
                        activeBuildOrReplaceJob ??= job;
                    }
                }
                else if (job.Kind == AutoBuildActionKind.QualityReplace)
                {
                    inFlightQualityReplace++;
                    if (matchesThisRecipe)
                    {
                        activeBuildOrReplaceJob ??= job;
                    }
                }
                else if (job.Kind == AutoBuildActionKind.DeconstructExcess)
                {
                    int count = job.TargetDeconstructItemIds != null && job.TargetDeconstructItemIds.Count > 0
                        ? job.TargetDeconstructItemIds.Count
                        : Math.Max(1, job.BatchOutputAmount);
                    inFlightDeconstruct += count;
                    activeDeconJob ??= job;
                }
            }

            int effectiveCount = eval.StorageCount + (entry.IncludeEquipped ? eval.EquippedCount : 0);

            // --- Case A: Min stock build ---
            if (eval.IsCraftable && entry.MinCount > 0 && effectiveCount + inFlightBuildUnits < entry.MinCount)
            {
                int unitsNeeded = Math.Max(1, entry.MinCount - (effectiveCount + inFlightBuildUnits));
                var buildStatus = TryPlanBuildOrReplace(
                    AutoBuildActionKind.Build,
                    eval,
                    bestBuilder,
                    targetOldItem: null,
                    unitsNeeded,
                    machineById,
                    claimedMachines,
                    claimedBots,
                    claimedItems,
                    out var action,
                    out var statusCode,
                    out string? statusArg);

                if (buildStatus && action != null)
                {
                    result.Actions.Add(action);
                    statusCode = AutoBuildStatusCode.Building;
                    statusArg = bestBuilderName;
                }

                result.Statuses.Add(new AutoBuildEntryStatus(
                    prefabId, eval.StorageCount, eval.EquippedCount,
                    bestBuilderName, bestBuilderQuality, bestDeconName,
                    statusCode, statusArg, eval.RecipeBatchAmount, recipeHash));
                continue;
            }

            // --- Case B: Quality replacement ---
            if (entry.ReplaceLowerQuality && eval.IsCraftable && eval.SupportsQuality && eval.CanDeconstruct &&
                inFlightQualityReplace == 0 && activeBuildOrReplaceJob == null)
            {
                if (eval.RecipeLocked)
                {
                    result.Statuses.Add(new AutoBuildEntryStatus(
                        prefabId, eval.StorageCount, eval.EquippedCount,
                        bestBuilderName, bestBuilderQuality, bestDeconName,
                        AutoBuildStatusCode.RecipeLocked, null, eval.RecipeBatchAmount, recipeHash));
                    continue;
                }

                if (bestBuilder != null)
                {
                    var upgradeTarget = FindLowestQualityUpgradeTarget(
                        eval.StorageItems,
                        bestBuilder.Value,
                        input.Config.QualityThresholdPercent,
                        claimedItems,
                        input.RetryTracker,
                        input.NowSeconds,
                        out double maxRemainingCooldown);

                    if (upgradeTarget.HasValue)
                    {
                        bool planned = TryPlanBuildOrReplace(
                            AutoBuildActionKind.QualityReplace,
                            eval,
                            bestBuilder,
                            upgradeTarget.Value,
                            unitsNeeded: 1,
                            machineById,
                            claimedMachines,
                            claimedBots,
                            claimedItems,
                            out var action,
                            out var statusCode,
                            out string? statusArg);

                        if (planned && action != null)
                        {
                            result.Actions.Add(action);
                            statusCode = AutoBuildStatusCode.Building;
                            statusArg = bestBuilderName;
                        }

                        result.Statuses.Add(new AutoBuildEntryStatus(
                            prefabId, eval.StorageCount, eval.EquippedCount,
                            bestBuilderName, bestBuilderQuality, bestDeconName,
                            statusCode, statusArg, eval.RecipeBatchAmount, recipeHash));
                        continue;
                    }
                    else if (maxRemainingCooldown > 0.0)
                    {
                        result.Statuses.Add(new AutoBuildEntryStatus(
                            prefabId, eval.StorageCount, eval.EquippedCount,
                            bestBuilderName, bestBuilderQuality, bestDeconName,
                            AutoBuildStatusCode.RetryCooldown,
                            Math.Ceiling(maxRemainingCooldown).ToString(CultureInfo.InvariantCulture),
                            eval.RecipeBatchAmount, recipeHash));
                        continue;
                    }
                }
            }

            // --- Case C: Max excess deconstruction (storage only) ---
            if (entry.MaxCount.HasValue && eval.CanDeconstruct &&
                eval.StorageCount - inFlightDeconstruct > entry.MaxCount.Value)
            {
                int excessCount = eval.StorageCount - inFlightDeconstruct - entry.MaxCount.Value;
                var target = FindExcessDeconstructTarget(eval.StorageItems, claimedItems);
                if (target.HasValue)
                {
                    ushort? freeDecon = FindFreeMachine(freeDeconstructors, claimedMachines);
                    if (!freeDecon.HasValue)
                    {
                        result.Statuses.Add(new AutoBuildEntryStatus(
                            prefabId, eval.StorageCount, eval.EquippedCount,
                            bestBuilderName, bestBuilderQuality, bestDeconName,
                            AutoBuildStatusCode.NoDeconstructor, null, eval.RecipeBatchAmount, recipeHash));
                        continue;
                    }

                    var availDeconBot = SelectBestAvailableDeconstructor(eval.DeconstructorBots, claimedBots);
                    if (availDeconBot == null)
                    {
                        result.Statuses.Add(new AutoBuildEntryStatus(
                            prefabId, eval.StorageCount, eval.EquippedCount,
                            bestBuilderName, bestBuilderQuality, bestDeconName,
                            AutoBuildStatusCode.WaitingForBot, bestDeconName, eval.RecipeBatchAmount, recipeHash));
                        continue;
                    }

                    var deconMachine = machineById[freeDecon.Value];
                    BotCarryCapacity botCap = availDeconBot.Value.CarryCapacity ?? BotCarryCapacity.Default;

                    var selectedTargets = SelectDeconstructBatch(
                        prefabId,
                        eval.StorageItems,
                        claimedItems,
                        excessCount,
                        eval.OutputMaxStackSizeChar,
                        eval.OutputMaxStackSizeContainer,
                        eval.OutputCarryKind,
                        eval.DeconstructOutputs,
                        botCap,
                        deconMachine);

                    claimedMachines.Add(freeDecon.Value);
                    claimedBots.Add(availDeconBot.Value.BotId);
                    for (int t = 0; t < selectedTargets.Count; t++)
                    {
                        claimedItems.Add(selectedTargets[t]);
                    }

                    result.Actions.Add(new PlannedAutoBuildAction(
                        Kind: AutoBuildActionKind.DeconstructExcess,
                        PrefabId: prefabId,
                        BotId: availDeconBot.Value.BotId,
                        MachineItemId: freeDecon.Value,
                        IngredientItemIds: Array.Empty<ushort>(),
                        TargetOldItemId: null,
                        TargetOldItemQuality: 0,
                        TargetDeconstructItemId: selectedTargets[0],
                        BotCapabilitySignature: 0,
                        RecipeHash: recipeHash,
                        CraftsPlanned: selectedTargets.Count,
                        TargetDeconstructItemIds: selectedTargets));

                    result.Statuses.Add(new AutoBuildEntryStatus(
                        prefabId, eval.StorageCount, eval.EquippedCount,
                        bestBuilderName, bestBuilderQuality, bestDeconName,
                        AutoBuildStatusCode.Deconstructing, availDeconBot.Value.BotName, eval.RecipeBatchAmount, recipeHash));
                    continue;
                }
            }

            // --- Case D: Already active or stocked ---
            if (activeBuildOrReplaceJob.HasValue)
            {
                result.Statuses.Add(new AutoBuildEntryStatus(
                    prefabId, eval.StorageCount, eval.EquippedCount,
                    bestBuilderName, bestBuilderQuality, bestDeconName,
                    AutoBuildStatusCode.Building, bestBuilderName, eval.RecipeBatchAmount, recipeHash));
            }
            else if (activeDeconJob.HasValue)
            {
                result.Statuses.Add(new AutoBuildEntryStatus(
                    prefabId, eval.StorageCount, eval.EquippedCount,
                    bestBuilderName, bestBuilderQuality, bestDeconName,
                    AutoBuildStatusCode.Deconstructing, bestDeconName, eval.RecipeBatchAmount, recipeHash));
            }
            else
            {
                result.Statuses.Add(new AutoBuildEntryStatus(
                    prefabId, eval.StorageCount, eval.EquippedCount,
                    bestBuilderName, bestBuilderQuality, bestDeconName,
                    AutoBuildStatusCode.Stocked, null, eval.RecipeBatchAmount, recipeHash));
            }
        }

        return result;
    }

    private static bool TryPlanBuildOrReplace(
        AutoBuildActionKind kind,
        EntryEvaluationInput eval,
        BuilderBotSnapshot? bestBuilder,
        StorageItemSnapshot? targetOldItem,
        int unitsNeeded,
        Dictionary<ushort, MachineSnapshot> machineById,
        HashSet<ushort> claimedMachines,
        HashSet<ushort> claimedBots,
        HashSet<ushort> claimedItems,
        out PlannedAutoBuildAction? action,
        out AutoBuildStatusCode statusCode,
        out string? statusArg)
    {
        action = null;
        statusArg = null;

        if (eval.RecipeLocked)
        {
            statusCode = AutoBuildStatusCode.RecipeLocked;
            return false;
        }

        if (eval.CandidateFabricatorIds.Count == 0)
        {
            statusCode = AutoBuildStatusCode.NoFabricator;
            return false;
        }

        if (bestBuilder == null)
        {
            statusCode = AutoBuildStatusCode.WaitingForBot;
            return false;
        }

        var builder = bestBuilder.Value;

        // Check ingredients for craft #1 first so MissingMaterials is accurately reported even if bot is busy.
        if (!TrySelectIngredients(
                eval.Entry.PrefabId,
                eval.Requirements,
                eval.IngredientPool,
                claimedItems,
                targetOldItem?.ItemId,
                out var firstCraftIngredients,
                out string? missingLabel))
        {
            statusCode = AutoBuildStatusCode.MissingMaterials;
            statusArg = missingLabel;
            return false;
        }

        // Strict single-best-bot rule: never fall back to a weaker bot while bestBuilder is busy.
        if (builder.IsBusy || claimedBots.Contains(builder.BotId))
        {
            statusCode = AutoBuildStatusCode.WaitingForBot;
            statusArg = builder.BotName;
            return false;
        }

        ushort? freeFabId = null;
        MachineSnapshot freeFab = default;
        for (int i = 0; i < eval.CandidateFabricatorIds.Count; i++)
        {
            ushort id = eval.CandidateFabricatorIds[i];
            if (!claimedMachines.Contains(id) &&
                machineById.TryGetValue(id, out var machine) &&
                machine.IsFree && !machine.IsDeconstructor)
            {
                freeFabId = id;
                freeFab = machine;
                break;
            }
        }

        if (!freeFabId.HasValue)
        {
            statusCode = AutoBuildStatusCode.NoFabricator;
            return false;
        }

        // Batch as many crafts as demand, available ingredients, and single-trip carry/machine capacity allow.
        var selectedIngredientIds = new List<ushort>(firstCraftIngredients);
        int craftsPlanned = 1;

        if (kind == AutoBuildActionKind.Build && unitsNeeded > 1)
        {
            int singleCraftOut = Math.Max(1, Math.Max(eval.RecipeBatchAmount, builder.ExpectedOutputAmount));
            int maxCraftsByDemand = Math.Min(64, (unitsNeeded + singleCraftOut - 1) / singleCraftOut);

            if (maxCraftsByDemand > 1)
            {
                var poolById = new Dictionary<ushort, IngredientCandidateSnapshot>(eval.IngredientPool.Count);
                for (int p = 0; p < eval.IngredientPool.Count; p++)
                {
                    poolById[eval.IngredientPool[p].ItemId] = eval.IngredientPool[p];
                }

                var batchClaimed = new HashSet<ushort>(claimedItems);
                for (int i = 0; i < firstCraftIngredients.Count; i++)
                {
                    batchClaimed.Add(firstCraftIngredients[i]);
                }

                var perCraftOffMachine = new List<IReadOnlyList<CarryItemSpec>>(maxCraftsByDemand)
                {
                    ExtractOffMachineSpecs(firstCraftIngredients, poolById)
                };

                BotCarryCapacity botCap = builder.CarryCapacity ?? BotCarryCapacity.Default;
                int fabInputCap = Math.Max(1, freeFab.InputCapacity);

                for (int nextCraft = 2; nextCraft <= maxCraftsByDemand; nextCraft++)
                {
                    if (!TrySelectIngredients(
                            eval.Entry.PrefabId,
                            eval.Requirements,
                            eval.IngredientPool,
                            batchClaimed,
                            targetOldItem?.ItemId,
                            out var nextIngredients,
                            out _))
                    {
                        break;
                    }

                    var nextSpecs = ExtractOffMachineSpecs(nextIngredients, poolById);
                    perCraftOffMachine.Add(nextSpecs);

                    if (!BatchCapacityCalculator.CanCompleteBuildBatchInSingleTrip(
                            craftsCount: nextCraft,
                            perCraftOffMachineInputs: perCraftOffMachine,
                            outputPrefabId: eval.Entry.PrefabId,
                            outputPerCraft: singleCraftOut,
                            outputMaxStackSizeChar: eval.OutputMaxStackSizeChar,
                            outputCarryKind: eval.OutputCarryKind,
                            botCapacity: botCap,
                            fabricatorInputCapacity: fabInputCap))
                    {
                        perCraftOffMachine.RemoveAt(perCraftOffMachine.Count - 1);
                        break;
                    }

                    craftsPlanned = nextCraft;
                    for (int i = 0; i < nextIngredients.Count; i++)
                    {
                        selectedIngredientIds.Add(nextIngredients[i]);
                        batchClaimed.Add(nextIngredients[i]);
                    }
                }
            }
        }

        claimedMachines.Add(freeFabId.Value);
        claimedBots.Add(builder.BotId);
        for (int i = 0; i < selectedIngredientIds.Count; i++)
        {
            claimedItems.Add(selectedIngredientIds[i]);
        }
        if (targetOldItem.HasValue)
        {
            claimedItems.Add(targetOldItem.Value.ItemId);
        }

        action = new PlannedAutoBuildAction(
            Kind: kind,
            PrefabId: eval.Entry.PrefabId,
            BotId: builder.BotId,
            MachineItemId: freeFabId.Value,
            IngredientItemIds: selectedIngredientIds,
            TargetOldItemId: targetOldItem?.ItemId,
            TargetOldItemQuality: targetOldItem?.Quality ?? 0,
            TargetDeconstructItemId: null,
            BotCapabilitySignature: builder.CapabilitySignature,
            RecipeHash: eval.Entry.RecipeHash,
            CraftsPlanned: craftsPlanned);

        statusCode = AutoBuildStatusCode.Building;
        statusArg = builder.BotName;
        return true;
    }

    private static List<CarryItemSpec> ExtractOffMachineSpecs(
        IReadOnlyList<ushort> ingredientIds,
        Dictionary<ushort, IngredientCandidateSnapshot> poolById)
    {
        var specs = new List<CarryItemSpec>(ingredientIds.Count);
        for (int i = 0; i < ingredientIds.Count; i++)
        {
            if (poolById.TryGetValue(ingredientIds[i], out var snap) && !snap.IsInTargetFabricatorOrLinked)
            {
                int condBucket = (int)Math.Round(snap.ConditionPercentage / 10f) * 10;
                specs.Add(new CarryItemSpec(
                    snap.PrefabId,
                    snap.Quality,
                    condBucket,
                    Math.Max(1, snap.MaxStackSizeChar),
                    Math.Max(1, snap.MaxStackSizeContainer),
                    snap.CarryKind));
            }
        }
        return specs;
    }

    private static List<ushort> SelectDeconstructBatch(
        string prefabId,
        IReadOnlyList<StorageItemSnapshot> storageItems,
        HashSet<ushort> claimedItems,
        int excessCount,
        int maxStackSizeChar,
        int maxStackSizeContainer,
        AutoBuildCarryKind carryKind,
        IReadOnlyList<DeconstructOutputSpec> deconstructOutputs,
        BotCarryCapacity botCap,
        MachineSnapshot deconMachine)
    {
        var candidates = new List<StorageItemSnapshot>();
        for (int i = 0; i < storageItems.Count; i++)
        {
            var s = storageItems[i];
            if (s.IsReserved || claimedItems.Contains(s.ItemId) || !s.CanSafelyDeconstruct) { continue; }
            candidates.Add(s);
        }

        candidates.Sort(static (a, b) =>
        {
            int q = a.Quality.CompareTo(b.Quality);
            return q != 0 ? q : a.ConditionPercentage.CompareTo(b.ConditionPercentage);
        });

        var selectedIds = new List<ushort>();
        var selectedSpecs = new List<CarryItemSpec>();
        int limit = Math.Min(excessCount, candidates.Count);

        for (int i = 0; i < limit; i++)
        {
            var s = candidates[i];
            int condBucket = (int)Math.Round(s.ConditionPercentage / 10f) * 10;
            var spec = new CarryItemSpec(
                prefabId,
                s.Quality,
                condBucket,
                Math.Max(1, maxStackSizeChar),
                Math.Max(1, maxStackSizeContainer),
                carryKind);

            selectedSpecs.Add(spec);

            // Always allow at least 1 excess item so single-item deconstruction works even with tight slots.
            if (selectedIds.Count > 0 &&
                !BatchCapacityCalculator.CanCompleteDeconstructBatchInSingleTrip(
                    selectedSpecs,
                    deconstructOutputs,
                    botCap,
                    mustCarryOutputsHome: deconMachine.IsOutpostMachine,
                    deconstructorInputCapacity: Math.Max(1, deconMachine.InputCapacity)))
            {
                selectedSpecs.RemoveAt(selectedSpecs.Count - 1);
                break;
            }

            selectedIds.Add(s.ItemId);
        }

        return selectedIds;
    }

    private static bool TrySelectIngredients(
        string targetPrefabId,
        IReadOnlyList<RecipeRequirementSnapshot> requirements,
        IReadOnlyList<IngredientCandidateSnapshot> pool,
        HashSet<ushort> claimedItems,
        ushort? excludedItemId,
        out List<ushort> selectedIds,
        out string? missingSummary)
    {
        selectedIds = new List<ushort>();
        missingSummary = null;

        var usedInRecipe = new HashSet<ushort>();
        var missingParts = new List<string>();

        for (int r = 0; r < requirements.Count; r++)
        {
            var req = requirements[r];
            int needed = req.Amount;
            int found = 0;

            var candidates = pool
                .Where(c =>
                    c.IsAvailable &&
                    !claimedItems.Contains(c.ItemId) &&
                    !usedInRecipe.Contains(c.ItemId) &&
                    (!excludedItemId.HasValue || c.ItemId != excludedItemId.Value) &&
                    (!string.Equals(c.PrefabId, targetPrefabId, StringComparison.OrdinalIgnoreCase) || req.MaxCondition < 1f) &&
                    req.AcceptablePrefabIds.Any(p => string.Equals(p, c.PrefabId, StringComparison.OrdinalIgnoreCase)) &&
                    IsConditionSuitable(req, c.ConditionPercentage))
                .OrderByDescending(c => c.IsInTargetFabricatorOrLinked)
                .ThenBy(c => c.Quality)
                .ThenBy(c => c.ConditionPercentage)
                .ThenByDescending(c => c.IsEmptyContainer)
                .ThenBy(c => c.Distance)
                .ToList();

            for (int c = 0; c < candidates.Count && found < needed; c++)
            {
                usedInRecipe.Add(candidates[c].ItemId);
                selectedIds.Add(candidates[c].ItemId);
                found++;
            }

            if (found < needed)
            {
                int shortCount = needed - found;
                missingParts.Add(shortCount > 1 ? $"{req.DisplayLabel} x{shortCount}" : req.DisplayLabel);
            }
        }

        if (missingParts.Count > 0)
        {
            selectedIds.Clear();
            missingSummary = string.Join(", ", missingParts);
            return false;
        }

        return true;
    }

    private static bool IsConditionSuitable(RecipeRequirementSnapshot req, float conditionPercentage)
    {
        if (req.UseCondition)
        {
            return conditionPercentage >= req.MinCondition * 100f &&
                   conditionPercentage <= req.MaxCondition * 100f;
        }

        return conditionPercentage >= req.MinCondition * 100f &&
               conditionPercentage <= req.MaxCondition * 100f;
    }

    private static BuilderBotSnapshot? SelectBestBuilder(IReadOnlyList<BuilderBotSnapshot> bots)
    {
        if (bots == null || bots.Count == 0) { return null; }
        BuilderBotSnapshot best = bots[0];
        for (int i = 1; i < bots.Count; i++)
        {
            if (QualityCalculator.CompareBuilderBots(bots[i], best) < 0)
            {
                best = bots[i];
            }
        }
        return best;
    }

    private static DeconstructorBotSnapshot? SelectBestDeconstructor(IReadOnlyList<DeconstructorBotSnapshot> bots)
    {
        if (bots == null || bots.Count == 0) { return null; }
        DeconstructorBotSnapshot best = bots[0];
        for (int i = 1; i < bots.Count; i++)
        {
            if (QualityCalculator.CompareDeconstructorBots(bots[i], best) < 0)
            {
                best = bots[i];
            }
        }
        return best;
    }

    private static DeconstructorBotSnapshot? SelectBestAvailableDeconstructor(
        IReadOnlyList<DeconstructorBotSnapshot> bots,
        HashSet<ushort> claimedBots)
    {
        DeconstructorBotSnapshot? best = null;
        for (int i = 0; i < bots.Count; i++)
        {
            var candidate = bots[i];
            if (candidate.IsBusy || claimedBots.Contains(candidate.BotId)) { continue; }
            if (!best.HasValue || QualityCalculator.CompareDeconstructorBots(candidate, best.Value) < 0)
            {
                best = candidate;
            }
        }
        return best;
    }

    private static StorageItemSnapshot? FindLowestQualityUpgradeTarget(
        IReadOnlyList<StorageItemSnapshot> storageItems,
        BuilderBotSnapshot bestBuilder,
        int thresholdPercent,
        HashSet<ushort> claimedItems,
        QualityRetryTracker? retryTracker,
        double nowSeconds,
        out double maxRemainingCooldown)
    {
        maxRemainingCooldown = 0.0;
        StorageItemSnapshot? best = null;

        for (int i = 0; i < storageItems.Count; i++)
        {
            var s = storageItems[i];
            if (s.IsReserved || claimedItems.Contains(s.ItemId) || !s.CanSafelyDeconstruct) { continue; }
            if (s.Quality >= QualityCalculator.MaxQualityTier) { continue; }
            if (bestBuilder.Distribution.ProbabilityStrictlyAbove(s.Quality) < thresholdPercent) { continue; }

            if (retryTracker != null &&
                retryTracker.IsOnCooldown(s.ItemId, bestBuilder.CapabilitySignature, nowSeconds, out double rem))
            {
                if (rem > maxRemainingCooldown) { maxRemainingCooldown = rem; }
                continue;
            }

            if (!best.HasValue ||
                s.Quality < best.Value.Quality ||
                (s.Quality == best.Value.Quality && s.ConditionPercentage < best.Value.ConditionPercentage))
            {
                best = s;
            }
        }

        return best;
    }

    private static StorageItemSnapshot? FindExcessDeconstructTarget(
        IReadOnlyList<StorageItemSnapshot> storageItems,
        HashSet<ushort> claimedItems)
    {
        StorageItemSnapshot? best = null;
        for (int i = 0; i < storageItems.Count; i++)
        {
            var s = storageItems[i];
            if (s.IsReserved || claimedItems.Contains(s.ItemId) || !s.CanSafelyDeconstruct) { continue; }

            if (!best.HasValue ||
                s.Quality < best.Value.Quality ||
                (s.Quality == best.Value.Quality && s.ConditionPercentage < best.Value.ConditionPercentage))
            {
                best = s;
            }
        }
        return best;
    }

    private static ushort? FindFreeMachine(List<ushort> candidates, HashSet<ushort> claimedMachines)
    {
        for (int i = 0; i < candidates.Count; i++)
        {
            if (!claimedMachines.Contains(candidates[i]))
            {
                return candidates[i];
            }
        }
        return null;
    }
}
