using ImprovedBots.Core.Loadout;
using FluentAssertions;
using Xunit;

namespace ImprovedBots.Tests.LoadoutTests;

public sealed class LoadoutResolverTests
{
    [Fact]
    public void Resolve_EarliestAssignedWearableSlotWins()
    {
        var first = new ImprovedBots.Core.Loadout.Loadout("a", "First");
        first.SetSlot(LoadoutSlot.Headgear, "baseballcap");

        var second = new ImprovedBots.Core.Loadout.Loadout("b", "Second");
        second.SetSlot(LoadoutSlot.Headgear, "ballistichelmet1");
        second.SetSlot(LoadoutSlot.Outer, "bodyarmor");

        var effective = LoadoutResolver.Resolve([first, second]);

        effective.Slots[LoadoutSlot.Headgear].Should().Be("baseballcap");
        effective.Slots[LoadoutSlot.Outer].Should().Be("bodyarmor");
    }

    [Fact]
    public void Resolve_UnionsGeneralItems_HighestCountWins()
    {
        var first = new ImprovedBots.Core.Loadout.Loadout("a", "First");
        first.AddOrUpdateItem("revolverround", 6);
        first.AddOrUpdateItem("bandage", 2);

        var second = new ImprovedBots.Core.Loadout.Loadout("b", "Second");
        second.AddOrUpdateItem("revolverround", 12);
        second.AddOrUpdateItem("wrench", 1);

        var effective = LoadoutResolver.Resolve([first, second]);

        effective.Items.Should().HaveCount(3);
        effective.Items[0].Should().BeEquivalentTo(new LoadoutEntry("revolverround", 12));
        effective.Items[1].Should().BeEquivalentTo(new LoadoutEntry("bandage", 2));
        effective.Items[2].Should().BeEquivalentTo(new LoadoutEntry("wrench", 1));
    }

    [Fact]
    public void ResolveWithSources_AttributesWinningSlotsAndSharedItems()
    {
        var first = new ImprovedBots.Core.Loadout.Loadout("a", "Captain");
        first.SetSlot(LoadoutSlot.Headgear, "baseballcap");
        first.AddOrUpdateItem("revolverround", 6);

        var second = new ImprovedBots.Core.Loadout.Loadout("b", "Security");
        second.SetSlot(LoadoutSlot.Headgear, "ballistichelmet1");
        second.SetSlot(LoadoutSlot.Backpack, "toolbelt");
        second.AddOrUpdateItem("revolverround", 12);
        second.AddOrUpdateItem("stunbaton", 1);

        var attributed = LoadoutResolver.ResolveWithSources([first, second]);

        attributed.Should().HaveCount(4);
        attributed[0].Should().BeEquivalentTo(new AttributedLoadoutItem(LoadoutSlot.Backpack, "toolbelt", 1, ["Security"]));
        attributed[1].Should().BeEquivalentTo(new AttributedLoadoutItem(LoadoutSlot.Headgear, "baseballcap", 1, ["Captain"]));
        attributed[2].Should().BeEquivalentTo(new AttributedLoadoutItem(null, "revolverround", 12, ["Captain", "Security"]));
        attributed[3].Should().BeEquivalentTo(new AttributedLoadoutItem(null, "stunbaton", 1, ["Security"]));
    }
}
