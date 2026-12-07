using FluentAssertions;
using ImprovedBots.Core.LootCorpses;
using Xunit;

namespace ImprovedBots.Tests.LootCorpses;

public sealed class SubClearanceNavigatorTests
{
    private static readonly WorldBounds SubBounds = new(-1000f, -300f, 1000f, 300f);

    [Fact]
    public void SegmentIntersectsBounds_HandlesParallelInsideAndOutsideSegments()
    {
        // Parallel horizontal inside Y range intersecting X range
        SubClearanceNavigator.SegmentIntersectsBounds(-1500f, 0f, 1500f, 0f, SubBounds).Should().BeTrue();
        // Parallel horizontal outside Y range
        SubClearanceNavigator.SegmentIntersectsBounds(-1500f, 400f, 1500f, 400f, SubBounds).Should().BeFalse();
        // Parallel vertical outside X range
        SubClearanceNavigator.SegmentIntersectsBounds(1100f, -500f, 1100f, 500f, SubBounds).Should().BeFalse();
        // Endpoint inside bounds
        SubClearanceNavigator.SegmentIntersectsBounds(0f, 0f, 0f, 500f, SubBounds).Should().BeTrue();
        // Diagonal just missing corner
        SubClearanceNavigator.SegmentIntersectsBounds(-1500f, 400f, -900f, 600f, SubBounds).Should().BeFalse();
    }

    [Fact]
    public void GetClearanceWaypoint_ReturnsNullWhenLineIsUnobstructed()
    {
        // Both above sub
        SubClearanceNavigator.GetClearanceWaypoint(-400f, 450f, 600f, 500f, SubBounds).Should().BeNull();
        // Both below sub
        SubClearanceNavigator.GetClearanceWaypoint(-400f, -450f, 600f, -500f, SubBounds).Should().BeNull();
    }

    [Fact]
    public void GetClearanceWaypoint_ClearsRecessedBottomAirlockVerticallyFirst()
    {
        // Bot just exited a recessed bottom airlock (within subBounds Y, below midY) heading to roof
        var wp = SubClearanceNavigator.GetClearanceWaypoint(100f, -200f, 100f, 400f, SubBounds);
        wp.Should().NotBeNull();
        wp!.Value.X.Should().Be(100f);
        wp.Value.Y.Should().Be(-500f);
    }

    [Fact]
    public void GetClearanceWaypoint_RoutesAroundCloserBowOrSternWhenBelowSub()
    {
        // Closer to left edge (-1000) and already below padMinY (-500)
        var left = SubClearanceNavigator.GetClearanceWaypoint(-600f, -550f, -500f, 400f, SubBounds);
        left.Should().NotBeNull();
        left!.Value.X.Should().Be(-1200f);
        left.Value.Y.Should().Be(-500f);

        // Closer to right edge (+1000)
        var right = SubClearanceNavigator.GetClearanceWaypoint(700f, -600f, 600f, 400f, SubBounds);
        right.Should().NotBeNull();
        right!.Value.X.Should().Be(1200f);
        right.Value.Y.Should().Be(-500f);
    }

    [Fact]
    public void GetClearanceWaypoint_RoutesVerticallyWhenAlreadyPastBowOrStern()
    {
        // Bot at stern (-1250, -350) trying to reach roof target (0, 350)
        var wp = SubClearanceNavigator.GetClearanceWaypoint(-1250f, -350f, 0f, 350f, SubBounds);
        wp.Should().NotBeNull();
        wp!.Value.X.Should().Be(-1200f);
        wp.Value.Y.Should().Be(500f);
    }
}
