using FluentAssertions;
using ImprovedBots.Core.DivingScooter;
using Xunit;

namespace ImprovedBots.Tests.DivingScooter;

public sealed class DivingScooterConfigTests
{
    [Fact]
    public void Defaults_Are10MetersAndEnabled()
    {
        DivingScooterConfig.DefaultRestrictNearSub.Should().BeTrue();
        DivingScooterConfig.MinSubClearanceMeters.Should().Be(10f);
        DivingScooterConfig.MinSubClearanceDisplayUnits.Should().Be(1000f);
    }

    [Fact]
    public void IsWithinSubClearance_ChecksAabbDistanceAccurately()
    {
        const float minX = -500f;
        const float minY = -200f;
        const float maxX = 500f;
        const float maxY = 200f;

        // Inside sub bounds
        DivingScooterConfig.IsWithinSubClearance(0f, 0f, minX, minY, maxX, maxY).Should().BeTrue();
        // 8 m outside roof (800 units)
        DivingScooterConfig.IsWithinSubClearance(0f, 1000f, minX, minY, maxX, maxY).Should().BeTrue();
        // Exactly 10 m outside roof (1000 units)
        DivingScooterConfig.IsWithinSubClearance(0f, 1200f, minX, minY, maxX, maxY).Should().BeTrue();
        // Just beyond 10 m (1001 units)
        DivingScooterConfig.IsWithinSubClearance(0f, 1201f, minX, minY, maxX, maxY).Should().BeFalse();
        // Diagonal outside corner (600^2 + 800^2 = 1000^2 -> within; 601^2 + 800^2 -> outside)
        DivingScooterConfig.IsWithinSubClearance(1100f, 1000f, minX, minY, maxX, maxY).Should().BeTrue();
        DivingScooterConfig.IsWithinSubClearance(1101f, 1000f, minX, minY, maxX, maxY).Should().BeFalse();
    }

    [Fact]
    public void ClampClearanceMeters_Enforces1To100RangeAndHandlesNaN()
    {
        DivingScooterConfig.ClampClearanceMeters(0f).Should().Be(1f);
        DivingScooterConfig.ClampClearanceMeters(1f).Should().Be(1f);
        DivingScooterConfig.ClampClearanceMeters(250f).Should().Be(100f);
        DivingScooterConfig.ClampClearanceMeters(45f).Should().Be(45f);
        DivingScooterConfig.ClampClearanceMeters(float.NaN).Should().Be(10f);
        DivingScooterConfig.ClampClearanceMeters(float.PositiveInfinity).Should().Be(10f);
        DivingScooterConfig.MetersToDisplayUnits(50f).Should().Be(5000f);
    }
}
