using System;
using Shared.Sync;

internal static class BuildingHpSyncTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("building hp clamp handles bounds and invalid floats", ClampHandlesBounds),
        ("building hp damage triggers ReceivedDamage", DamageTriggersEvent),
        ("building hp partial repair triggers PartiallyRepaired only", PartialRepairTriggersEvent),
        ("building hp full repair triggers Partial and FullyRepaired", FullRepairTriggersEvents),
        ("building hp unchanged at max self-heals stuck imperfect", UnchangedAtMaxSelfHeals),
        ("building hp unchanged when healthy or damaged stays quiet", UnchangedStaysQuiet),
    };

    static void ClampHandlesBounds()
    {
        Check.Equal(0, BuildingHpSyncRules.ClampHitPoints(-5f, 100, 80));
        Check.Equal(100, BuildingHpSyncRules.ClampHitPoints(150f, 100, 80));
        Check.Equal(84, BuildingHpSyncRules.ClampHitPoints(83.6f, 100, 80));
        Check.Equal(80, BuildingHpSyncRules.ClampHitPoints(float.NaN, 100, 80));
        Check.Equal(80, BuildingHpSyncRules.ClampHitPoints(float.PositiveInfinity, 100, 80));
        Check.Equal(0, BuildingHpSyncRules.ClampHitPoints(10f, 0, 0));
    }

    static void DamageTriggersEvent()
    {
        Check.Equal(BuildingHpSyncEvents.ReceivedDamage, BuildingHpSyncRules.GetEvents(100, 84, 100, isInHealthyPerfect: true));
        Check.Equal(BuildingHpSyncEvents.ReceivedDamage, BuildingHpSyncRules.GetEvents(10, 0, 10, isInHealthyPerfect: false));
    }

    static void PartialRepairTriggersEvent()
    {
        Check.Equal(BuildingHpSyncEvents.PartiallyRepaired, BuildingHpSyncRules.GetEvents(84, 95, 100, isInHealthyPerfect: false));
    }

    static void FullRepairTriggersEvents()
    {
        var expected = BuildingHpSyncEvents.PartiallyRepaired | BuildingHpSyncEvents.FullyRepaired;
        Check.Equal(expected, BuildingHpSyncRules.GetEvents(84, 100, 100, isInHealthyPerfect: false));
        Check.Equal(expected, BuildingHpSyncRules.GetEvents(0, 10, 10, isInHealthyPerfect: false));
    }

    static void UnchangedAtMaxSelfHeals()
    {
        var expected = BuildingHpSyncEvents.PartiallyRepaired | BuildingHpSyncEvents.FullyRepaired;
        Check.Equal(expected, BuildingHpSyncRules.GetEvents(100, 100, 100, isInHealthyPerfect: false));
        Check.Equal(BuildingHpSyncEvents.None, BuildingHpSyncRules.GetEvents(100, 100, 100, isInHealthyPerfect: true));
    }

    static void UnchangedStaysQuiet()
    {
        Check.Equal(BuildingHpSyncEvents.None, BuildingHpSyncRules.GetEvents(84, 84, 100, isInHealthyPerfect: false));
        Check.Equal(BuildingHpSyncEvents.None, BuildingHpSyncRules.GetEvents(0, 0, 10, isInHealthyPerfect: false));
    }
}
