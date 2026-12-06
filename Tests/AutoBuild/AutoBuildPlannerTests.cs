using System;
using System.Collections.Generic;
using ImprovedBots.Core.AutoBuild;
using FluentAssertions;
using Xunit;

namespace ImprovedBots.Tests.AutoBuildTests;

public sealed class AutoBuildPlannerTests
{
    private static BuilderBotSnapshot MakeBot(ushort id, string name, float skill, bool busy = false)
    {
        var dist = QualityCalculator.Calculate(new QualityCalcInput(
            SupportsQuality: true,
            MaxStackSize: 1,
            FixedRecipeQuality: null,
            StatQualityBonus: 0f,
            Skills: [new QualitySkillRequirement("mechanical", 20f, skill)]));
        return new BuilderBotSnapshot(id, name, dist, 1, 10f, busy, (int)skill);
    }

    [Fact]
    public void PriorityOrder_GivesHigherEntryFirstClaimOnIngredientsAndFabricator()
    {
        var config = new AutoBuildConfig();
        config.Entries.Add(new AutoBuildEntry("weldingtool", minCount: 1));
        config.Entries.Add(new AutoBuildEntry("plasmacutter", minCount: 1));

        var sharedSteel = new IngredientCandidateSnapshot(101, "steel", 0, 100f, false, true, 5f, true);
        var fab = new MachineSnapshot(200, IsFree: true, IsDeconstructor: false);
        var bestBot = MakeBot(1, "Arthur", 80f);

        var req = new RecipeRequirementSnapshot(["steel"], 1, 0f, 1f, false, "Steel Bar");

        var result = AutoBuildPlanner.Evaluate(new AutoBuildPlanInput
        {
            Config = config,
            NowSeconds = 100.0,
            Machines = [fab],
            Entries =
            [
                new EntryEvaluationInput
                {
                    Entry = config.Entries[0],
                    IsCraftable = true,
                    Requirements = [req],
                    CandidateFabricatorIds = [200],
                    BuilderBots = [bestBot],
                    IngredientPool = [sharedSteel]
                },
                new EntryEvaluationInput
                {
                    Entry = config.Entries[1],
                    IsCraftable = true,
                    Requirements = [req],
                    CandidateFabricatorIds = [200],
                    BuilderBots = [bestBot],
                    IngredientPool = [sharedSteel]
                }
            ]
        });

        result.Actions.Should().ContainSingle();
        result.Actions[0].PrefabId.Should().Be("weldingtool");
        result.Statuses[0].Status.Should().Be(AutoBuildStatusCode.Building);
        result.Statuses[1].Status.Should().Be(AutoBuildStatusCode.MissingMaterials);
    }

    [Fact]
    public void StrictSingleBestBot_WaitsForBusyBestBot_NeverFallsBackToWeakerBot()
    {
        var config = new AutoBuildConfig();
        config.Entries.Add(new AutoBuildEntry("weldingtool", minCount: 1));

        var bestBusy = MakeBot(1, "Arthur", 90f, busy: true);
        var weakerFree = MakeBot(2, "Bea", 30f, busy: false);

        var result = AutoBuildPlanner.Evaluate(new AutoBuildPlanInput
        {
            Config = config,
            NowSeconds = 100.0,
            Machines = [new MachineSnapshot(200, IsFree: true, IsDeconstructor: false)],
            Entries =
            [
                new EntryEvaluationInput
                {
                    Entry = config.Entries[0],
                    IsCraftable = true,
                    Requirements = [new RecipeRequirementSnapshot(["steel"], 1, 0f, 1f, false, "Steel Bar")],
                    CandidateFabricatorIds = [200],
                    BuilderBots = [weakerFree, bestBusy],
                    IngredientPool = [new IngredientCandidateSnapshot(101, "steel", 0, 100f, false, true, 5f, true)]
                }
            ]
        });

        result.Actions.Should().BeEmpty();
        result.Statuses[0].Status.Should().Be(AutoBuildStatusCode.WaitingForBot);
        result.Statuses[0].BestBuilderName.Should().Be("Arthur");
    }

    [Fact]
    public void IngredientPreference_AndSelfConsumePrevention_AndDipBelowOtherMin()
    {
        var config = new AutoBuildConfig();
        config.Entries.Add(new AutoBuildEntry("steel", minCount: 2));
        config.Entries.Add(new AutoBuildEntry("weldingtool", minCount: 1));

        // 2 steel bars in storage (at steel Min), plus a weldingtool in pool (must never self-consume)
        var linkedSteel = new IngredientCandidateSnapshot(101, "steel", 1, 100f, IsInTargetFabricatorOrLinked: true, true, 50f, true);
        var looseQ0Steel = new IngredientCandidateSnapshot(102, "steel", 0, 50f, IsInTargetFabricatorOrLinked: false, true, 5f, true);

        var result = AutoBuildPlanner.Evaluate(new AutoBuildPlanInput
        {
            Config = config,
            NowSeconds = 100.0,
            Machines = [new MachineSnapshot(200, IsFree: true, IsDeconstructor: false)],
            Entries =
            [
                new EntryEvaluationInput
                {
                    Entry = config.Entries[0],
                    IsCraftable = true,
                    StorageCount = 2,
                    BuilderBots = [MakeBot(1, "Arthur", 80f)]
                },
                new EntryEvaluationInput
                {
                    Entry = config.Entries[1],
                    IsCraftable = true,
                    StorageCount = 0,
                    Requirements = [new RecipeRequirementSnapshot(["steel"], 1, 0f, 1f, false, "Steel Bar")],
                    CandidateFabricatorIds = [200],
                    BuilderBots = [MakeBot(1, "Arthur", 80f)],
                    IngredientPool = [looseQ0Steel, linkedSteel]
                }
            ]
        });

        result.Actions.Should().ContainSingle();
        result.Actions[0].PrefabId.Should().Be("weldingtool");
        // Linked container item wins over non-linked
        result.Actions[0].IngredientItemIds.Should().Equal(101);
    }

    [Fact]
    public void MaxDeconstruction_CountsStorageOnly_AndPicksLowestQualityThenCondition()
    {
        var config = new AutoBuildConfig();
        config.Entries.Add(new AutoBuildEntry("wrench", minCount: 0, maxCount: 2, includeEquipped: true));

        var result = AutoBuildPlanner.Evaluate(new AutoBuildPlanInput
        {
            Config = config,
            NowSeconds = 100.0,
            Machines = [new MachineSnapshot(300, IsFree: true, IsDeconstructor: true)],
            Entries =
            [
                new EntryEvaluationInput
                {
                    Entry = config.Entries[0],
                    CanDeconstruct = true,
                    StorageCount = 3,
                    EquippedCount = 5, // ignored for Max
                    StorageItems =
                    [
                        new StorageItemSnapshot(10, Quality: 2, ConditionPercentage: 100f, IsReserved: false, CanSafelyDeconstruct: true),
                        new StorageItemSnapshot(11, Quality: 0, ConditionPercentage: 80f, IsReserved: false, CanSafelyDeconstruct: true),
                        new StorageItemSnapshot(12, Quality: 0, ConditionPercentage: 30f, IsReserved: false, CanSafelyDeconstruct: true)
                    ],
                    DeconstructorBots =
                    [
                        new DeconstructorBotSnapshot(1, "BotA", 0f, 1.0f, false, 10f),
                        new DeconstructorBotSnapshot(2, "BotB", 1f, 1.2f, false, 20f)
                    ]
                }
            ]
        });

        result.Actions.Should().ContainSingle();
        var action = result.Actions[0];
        action.Kind.Should().Be(AutoBuildActionKind.DeconstructExcess);
        action.BotId.Should().Be(2);
        action.TargetDeconstructItemId.Should().Be(12); // Q0, 30% condition
    }

    [Fact]
    public void LiveCancellation_CancelsBuildJobWhenEffectiveCountSatisfied()
    {
        var config = new AutoBuildConfig();
        config.Entries.Add(new AutoBuildEntry("weldingtool", minCount: 2, includeEquipped: true));
        var jobId = Guid.NewGuid();

        var result = AutoBuildPlanner.Evaluate(new AutoBuildPlanInput
        {
            Config = config,
            NowSeconds = 100.0,
            ActiveJobs =
            [
                new ActiveJobSnapshot(jobId, AutoBuildActionKind.Build, "weldingtool", 200, 1, null, null, 1, FabricationStarted: true)
            ],
            Entries =
            [
                new EntryEvaluationInput
                {
                    Entry = config.Entries[0],
                    IsCraftable = true,
                    StorageCount = 1,
                    EquippedCount = 1 // 1 + 1 >= 2
                }
            ]
        });

        result.JobIdsToCancel.Should().Equal(jobId);
    }

    [Fact]
    public void LiveCancellation_DoesNotCancelPostFabricationBuildJob()
    {
        var config = new AutoBuildConfig();
        config.Entries.Add(new AutoBuildEntry("weldingtool", minCount: 2, includeEquipped: true));
        var jobId = Guid.NewGuid();

        var result = AutoBuildPlanner.Evaluate(new AutoBuildPlanInput
        {
            Config = config,
            NowSeconds = 100.0,
            ActiveJobs =
            [
                new ActiveJobSnapshot(jobId, AutoBuildActionKind.Build, "weldingtool", 200, 1, null, null, 1, FabricationStarted: true, IsPostFabrication: true)
            ],
            Entries =
            [
                new EntryEvaluationInput
                {
                    Entry = config.Entries[0],
                    IsCraftable = true,
                    StorageCount = 2,
                    EquippedCount = 0
                }
            ]
        });

        result.JobIdsToCancel.Should().BeEmpty();
    }

    [Fact]
    public void LiveCancellation_DoesNotCancelQualityReplaceDuringDeconstructPhase()
    {
        var config = new AutoBuildConfig();
        config.Entries.Add(new AutoBuildEntry("weldingtool", minCount: 1, replaceLowerQuality: true));
        var jobId = Guid.NewGuid();

        var result = AutoBuildPlanner.Evaluate(new AutoBuildPlanInput
        {
            Config = config,
            NowSeconds = 100.0,
            ActiveJobs =
            [
                new ActiveJobSnapshot(jobId, AutoBuildActionKind.QualityReplace, "weldingtool", 200, 1, TargetOldItemId: null, TargetDeconstructItemId: 42, BatchOutputAmount: 1, FabricationStarted: true, IsPostFabrication: true)
            ],
            Entries =
            [
                new EntryEvaluationInput
                {
                    Entry = config.Entries[0],
                    IsCraftable = true,
                    CanDeconstruct = true,
                    SupportsQuality = true,
                    StorageCount = 2
                }
            ]
        });

        result.JobIdsToCancel.Should().BeEmpty();
    }
}
