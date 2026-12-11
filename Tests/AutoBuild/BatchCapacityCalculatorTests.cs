using System;
using System.Collections.Generic;
using ImprovedBots.Core.AutoBuild;
using FluentAssertions;
using Xunit;

namespace ImprovedBots.Tests.AutoBuildTests;

public sealed class BatchCapacityCalculatorTests
{
    private static BuilderBotSnapshot MakeBot(ushort id, string name, float skill, BotCarryCapacity? cap = null)
    {
        var dist = QualityCalculator.Calculate(new QualityCalcInput(
            SupportsQuality: false,
            MaxStackSize: 8,
            FixedRecipeQuality: null,
            StatQualityBonus: 0f,
            Skills: [new QualitySkillRequirement("mechanical", 20f, skill)]));
        return new BuilderBotSnapshot(id, name, dist, 1, 10f, IsBusy: false, (int)skill, cap);
    }

    [Fact]
    public void SteelBars_BatchesFullStackOf8_InOneTrip_EvenWithOnly2FreeSlots()
    {
        // Iron stacks to 8 (1 slot), Carbon stacks to 8 (1 slot) -> 2 outbound slots.
        // At fabricator (cap 5), both deposit into input (0 overflow), and 8 Steel Bars stack into 1 return slot!
        var config = new AutoBuildConfig();
        config.Entries.Add(new AutoBuildEntry("steel", minCount: 8));

        var pool = new List<IngredientCandidateSnapshot>();
        for (ushort i = 0; i < 8; i++)
        {
            pool.Add(new IngredientCandidateSnapshot((ushort)(100 + i), "iron", 0, 100f, false, true, 5f, true, MaxStackSizeChar: 8, MaxStackSizeContainer: 8));
            pool.Add(new IngredientCandidateSnapshot((ushort)(200 + i), "carbon", 0, 100f, false, true, 5f, true, MaxStackSizeChar: 8, MaxStackSizeContainer: 8));
        }

        var result = AutoBuildPlanner.Evaluate(new AutoBuildPlanInput
        {
            Config = config,
            NowSeconds = 100.0,
            Machines = [new MachineSnapshot(500, IsFree: true, IsDeconstructor: false, InputCapacity: 5, IsOutpostMachine: true)],
            Entries =
            [
                new EntryEvaluationInput
                {
                    Entry = config.Entries[0],
                    IsCraftable = true,
                    OutputMaxStackSizeChar = 8,
                    OutputMaxStackSizeContainer = 8,
                    OutputCarryKind = AutoBuildCarryKind.General,
                    Requirements =
                    [
                        new RecipeRequirementSnapshot(["iron"], 1, 0f, 1f, false, "Iron"),
                        new RecipeRequirementSnapshot(["carbon"], 1, 0f, 1f, false, "Carbon")
                    ],
                    CandidateFabricatorIds = [500],
                    BuilderBots = [MakeBot(1, "Micheal Aker", 60f, new BotCarryCapacity(FreeGeneralSlots: 2, FreeHandSlots: 0))],
                    IngredientPool = pool
                }
            ]
        });

        result.Actions.Should().ContainSingle();
        result.Actions[0].CraftsPlanned.Should().Be(8);
        result.Actions[0].IngredientItemIds.Should().HaveCount(16);
    }

    [Fact]
    public void NonStackableRecycle_FuelRods_ReusesFreedInputSlotsForOutputs()
    {
        // 1 Empty Fuel Rod (stack 1) + 1 Uranium (stack 8) -> 1 Fuel Rod (stack 1).
        // With 4 free slots and fab InputCapacity 5:
        // 3 crafts = 3 Empty Fuel Rods (3 slots) + 3 Uranium (1 slot) = 4 outbound slots <= 4,
        // all 4 deposit into fab InputContainer (4 <= 5), and 3 Fuel Rods return in 3 slots <= 4!
        // 4 crafts would need 4 Empty Fuel Rods + 1 Uranium = 5 outbound slots > 4, so capped cleanly at 3!
        var config = new AutoBuildConfig();
        config.Entries.Add(new AutoBuildEntry("fuelrod", minCount: 5, recipeHash: 42));

        var pool = new List<IngredientCandidateSnapshot>();
        for (ushort i = 0; i < 5; i++)
        {
            pool.Add(new IngredientCandidateSnapshot((ushort)(100 + i), "fuelrod", 0, 0f, false, true, 5f, true, MaxStackSizeChar: 1, MaxStackSizeContainer: 1));
            pool.Add(new IngredientCandidateSnapshot((ushort)(200 + i), "uranium", 0, 100f, false, true, 5f, true, MaxStackSizeChar: 8, MaxStackSizeContainer: 8));
        }

        var result = AutoBuildPlanner.Evaluate(new AutoBuildPlanInput
        {
            Config = config,
            NowSeconds = 100.0,
            Machines = [new MachineSnapshot(500, IsFree: true, IsDeconstructor: false, InputCapacity: 5, IsOutpostMachine: true)],
            Entries =
            [
                new EntryEvaluationInput
                {
                    Entry = config.Entries[0],
                    IsCraftable = true,
                    OutputMaxStackSizeChar = 1,
                    OutputMaxStackSizeContainer = 1,
                    OutputCarryKind = AutoBuildCarryKind.General,
                    Requirements =
                    [
                        new RecipeRequirementSnapshot(["fuelrod"], 1, 0f, 0.1f, false, "Fuel Rod (≤10%)"),
                        new RecipeRequirementSnapshot(["uranium"], 1, 0f, 1f, false, "Uranium")
                    ],
                    CandidateFabricatorIds = [500],
                    BuilderBots = [MakeBot(1, "Althea", 80f, new BotCarryCapacity(FreeGeneralSlots: 4, FreeHandSlots: 0))],
                    IngredientPool = pool
                }
            ]
        });

        result.Actions.Should().ContainSingle();
        result.Actions[0].CraftsPlanned.Should().Be(3);
        result.Actions[0].IngredientItemIds.Should().HaveCount(6);
    }

    [Fact]
    public void TwoHandedOutput_CapsBatchAtOnePerTrip()
    {
        var config = new AutoBuildConfig();
        config.Entries.Add(new AutoBuildEntry("railgunshell", minCount: 4));

        var pool = new List<IngredientCandidateSnapshot>();
        for (ushort i = 0; i < 4; i++)
        {
            pool.Add(new IngredientCandidateSnapshot((ushort)(100 + i), "steel", 0, 100f, false, true, 5f, true, MaxStackSizeChar: 8, MaxStackSizeContainer: 8));
        }

        var result = AutoBuildPlanner.Evaluate(new AutoBuildPlanInput
        {
            Config = config,
            NowSeconds = 100.0,
            Machines = [new MachineSnapshot(500, IsFree: true, IsDeconstructor: false, InputCapacity: 5, IsOutpostMachine: true)],
            Entries =
            [
                new EntryEvaluationInput
                {
                    Entry = config.Entries[0],
                    IsCraftable = true,
                    OutputMaxStackSizeChar = 1,
                    OutputMaxStackSizeContainer = 1,
                    OutputCarryKind = AutoBuildCarryKind.TwoHanded,
                    Requirements = [new RecipeRequirementSnapshot(["steel"], 1, 0f, 1f, false, "Steel Bar")],
                    CandidateFabricatorIds = [500],
                    BuilderBots = [MakeBot(1, "Bot", 60f, new BotCarryCapacity(FreeGeneralSlots: 6, FreeHandSlots: 2))],
                    IngredientPool = pool
                }
            ]
        });

        result.Actions.Should().ContainSingle();
        result.Actions[0].CraftsPlanned.Should().Be(1);
    }

    [Fact]
    public void OneHandOnlyOutput_AmmoBoxes_BatchesUpToTwoWithTwoFreeHands()
    {
        var config = new AutoBuildConfig();
        config.Entries.Add(new AutoBuildEntry("coilgunammobox", minCount: 4));

        var pool = new List<IngredientCandidateSnapshot>();
        for (ushort i = 0; i < 4; i++)
        {
            pool.Add(new IngredientCandidateSnapshot((ushort)(100 + i), "aluminium", 0, 100f, false, true, 5f, true, MaxStackSizeChar: 8, MaxStackSizeContainer: 8));
        }

        var result = AutoBuildPlanner.Evaluate(new AutoBuildPlanInput
        {
            Config = config,
            NowSeconds = 100.0,
            Machines = [new MachineSnapshot(500, IsFree: true, IsDeconstructor: false, InputCapacity: 5, IsOutpostMachine: true)],
            Entries =
            [
                new EntryEvaluationInput
                {
                    Entry = config.Entries[0],
                    IsCraftable = true,
                    OutputMaxStackSizeChar = 1,
                    OutputMaxStackSizeContainer = 1,
                    OutputCarryKind = AutoBuildCarryKind.OneHandOnly,
                    Requirements = [new RecipeRequirementSnapshot(["aluminium"], 1, 0f, 1f, false, "Aluminium")],
                    CandidateFabricatorIds = [500],
                    BuilderBots = [MakeBot(1, "Bot", 60f, new BotCarryCapacity(FreeGeneralSlots: 6, FreeHandSlots: 2))],
                    IngredientPool = pool
                }
            ]
        });

        result.Actions.Should().ContainSingle();
        result.Actions[0].CraftsPlanned.Should().Be(2);
    }

    [Fact]
    public void OutpostDeconstructExcess_BatchesMultipleItems_RespectingOutputCarrySlots()
    {
        // 5 excess wrenches (stack 1 each), each deconstructs into 1 Iron (stack 8).
        // Bot has 3 free general slots -> can carry 3 wrenches outbound, deconstruct all 3, and carry 3 Iron (1 slot) home!
        var config = new AutoBuildConfig();
        config.Entries.Add(new AutoBuildEntry("wrench", minCount: 0, maxCount: 1));

        var storage = new List<StorageItemSnapshot>
        {
            new(10, Quality: 2, ConditionPercentage: 100f, IsReserved: false, CanSafelyDeconstruct: true),
            new(11, Quality: 0, ConditionPercentage: 50f, IsReserved: false, CanSafelyDeconstruct: true),
            new(12, Quality: 0, ConditionPercentage: 60f, IsReserved: false, CanSafelyDeconstruct: true),
            new(13, Quality: 0, ConditionPercentage: 70f, IsReserved: false, CanSafelyDeconstruct: true),
            new(14, Quality: 0, ConditionPercentage: 80f, IsReserved: false, CanSafelyDeconstruct: true),
            new(15, Quality: 0, ConditionPercentage: 90f, IsReserved: false, CanSafelyDeconstruct: true)
        };

        var result = AutoBuildPlanner.Evaluate(new AutoBuildPlanInput
        {
            Config = config,
            NowSeconds = 100.0,
            Machines = [new MachineSnapshot(600, IsFree: true, IsDeconstructor: true, InputCapacity: 5, IsOutpostMachine: true)],
            Entries =
            [
                new EntryEvaluationInput
                {
                    Entry = config.Entries[0],
                    CanDeconstruct = true,
                    OutputMaxStackSizeChar = 1,
                    OutputMaxStackSizeContainer = 1,
                    OutputCarryKind = AutoBuildCarryKind.General,
                    DeconstructOutputs = [new DeconstructOutputSpec("iron", 1, 8, AutoBuildCarryKind.General)],
                    StorageCount = 6,
                    StorageItems = storage,
                    DeconstructorBots =
                    [
                        new DeconstructorBotSnapshot(1, "BotA", 1f, 1.0f, IsBusy: false, Distance: 10f, CarryCapacity: new BotCarryCapacity(3, 0))
                    ]
                }
            ]
        });

        result.Actions.Should().ContainSingle();
        var action = result.Actions[0];
        action.Kind.Should().Be(AutoBuildActionKind.DeconstructExcess);
        action.TargetDeconstructItemIds.Should().Equal(11, 12, 13);
        action.CraftsPlanned.Should().Be(3);
    }

    [Fact]
    public void IngredientsAlreadyInFabricator_DoNotConsumeOutboundCarrySlots()
    {
        // Bot has only 1 free general slot (0 free hands), wants 4 Steel Bars.
        // 4 Iron are ALREADY in the outpost fabricator input; 4 Carbon are on the sub (1 stack = 1 slot).
        // Outbound = 1 slot (Carbon) <= 1, Return = 1 slot (4 Steel Bars) <= 1 -> all 4 craft in ONE trip!
        var config = new AutoBuildConfig();
        config.Entries.Add(new AutoBuildEntry("steel", minCount: 4));

        var pool = new List<IngredientCandidateSnapshot>();
        for (ushort i = 0; i < 4; i++)
        {
            pool.Add(new IngredientCandidateSnapshot((ushort)(100 + i), "iron", 0, 100f, IsInTargetFabricatorOrLinked: true, true, 0f, true, MaxStackSizeChar: 8, MaxStackSizeContainer: 8));
            pool.Add(new IngredientCandidateSnapshot((ushort)(200 + i), "carbon", 0, 100f, IsInTargetFabricatorOrLinked: false, true, 5f, true, MaxStackSizeChar: 8, MaxStackSizeContainer: 8));
        }

        var result = AutoBuildPlanner.Evaluate(new AutoBuildPlanInput
        {
            Config = config,
            NowSeconds = 100.0,
            Machines = [new MachineSnapshot(500, IsFree: true, IsDeconstructor: false, InputCapacity: 5, IsOutpostMachine: true)],
            Entries =
            [
                new EntryEvaluationInput
                {
                    Entry = config.Entries[0],
                    IsCraftable = true,
                    OutputMaxStackSizeChar = 8,
                    OutputMaxStackSizeContainer = 8,
                    OutputCarryKind = AutoBuildCarryKind.General,
                    Requirements =
                    [
                        new RecipeRequirementSnapshot(["iron"], 1, 0f, 1f, false, "Iron"),
                        new RecipeRequirementSnapshot(["carbon"], 1, 0f, 1f, false, "Carbon")
                    ],
                    CandidateFabricatorIds = [500],
                    BuilderBots = [MakeBot(1, "Bot", 60f, new BotCarryCapacity(FreeGeneralSlots: 1, FreeHandSlots: 0))],
                    IngredientPool = pool
                }
            ]
        });

        result.Actions.Should().ContainSingle();
        result.Actions[0].CraftsPlanned.Should().Be(4);
    }
}
