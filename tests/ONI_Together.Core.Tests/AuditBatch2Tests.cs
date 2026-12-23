#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Shared.SharedUniverse;
using Shared.Sync;

/// <summary>Audit 2026-12-22, batch 2: a planet that is paused on its own really stands still, and players see it as it is.</summary>
internal static class AuditBatch2Tests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("AUD2 S3-14: players who do not come back from a reload are found once the time to load is over", NoShowsAfterTheTimeout),
        ("AUD2 S3-14: reused slots and duplicate names cannot consume another player's load", ReusedLoadingSlot),
        ("AUD2 S3-08: resume all leaves the planets a rollback still holds", ResumableIsPausedMinusLocked),
        ("AUD2 S3-07: a shower on its way keeps its distance over a pause", ShowerKeepsItsDistance),
        ("AUD2 S4-01: a paused pipe cell goes out once, reliably, and never by the periodic refresh", PausedPipeCells),
        ("AUD2 S4-01: conduit pause transitions distinguish every U60 world id", PausedPipeWorlds),
        ("AUD2 S3-05: a rocket in flight stops with the player it belongs to and flies on with their planet", FlyingInteriors),
        ("AUD2 S3-11: ending the session resumes a pause once; the next session does not count it again", SessionEndSettlesPauses),
        ("AUD2 S3-12: a stamp read from the save late is moved by all the time owed, never into the future", LateStampShift),
    };

    private static void ReusedLoadingSlot()
    {
        const string a = "guid:11111111111111111111111111111111", b = "guid:22222222222222222222222222222222";
        AssertTrue(!ReturnRosterRules.MatchesLoad(a, b, legacyMatch: true));
        AssertTrue(ReturnRosterRules.MatchesLoad(a, a, legacyMatch: false));
        AssertTrue(!ReturnRosterRules.MatchesLoad("conn:12", b, legacyMatch: true));
        AssertTrue(ReturnRosterRules.MatchesLoad("conn:12", "conn:4", legacyMatch: true));
        AssertTrue(ReturnRosterRules.MatchesLoad(null, a, legacyMatch: true));
        AssertTrue(!ReturnRosterRules.MatchesLoad(null, a, legacyMatch: false));
    }

    private static void NoShowsAfterTheTimeout()
    {
        var before = new[] { "guid:a", "guid:b", "guid:c", "" };
        var ready = new HashSet<string> { "guid:b" }; // or at least connected
        AssertEqual(0, ReturnRosterRules.ComputeNoShows(before, ready, elapsedSeconds: 389.9, timeoutSeconds: 390.0).Count);
        AssertEqual("guid:a,guid:c", string.Join(",", ReturnRosterRules.ComputeNoShows(before, ready, 390.0, 390.0)));
        ready.Add("guid:c"); // connected again, still loading
        AssertEqual("guid:a", string.Join(",", ReturnRosterRules.ComputeNoShows(before, ready, 390.0, 390.0)));
        ready.UnionWith(before);
        AssertEqual(0, ReturnRosterRules.ComputeNoShows(before, ready, 1000.0, 390.0).Count);
        AssertEqual(0, ReturnRosterRules.ComputeNoShows(null, ready, 1000.0, 390.0).Count);
    }

    private static void ResumableIsPausedMinusLocked()
    {
        var resumable = WorldTimelineModel.ResumableWorlds(new[] { 0, 4, 7 }, id => id == 4 || id == 9, out var locked);
        AssertEqual("0,7", string.Join(",", resumable));
        AssertEqual("4", string.Join(",", locked)); // 9 is locked too, but it was not paused

        AssertEqual(2, WorldTimelineModel.ResumableWorlds(new[] { 0, 7 }, _ => false, out var none).Count);
        AssertEqual(0, none.Count);
        AssertEqual(0, WorldTimelineModel.ResumableWorlds(new[] { 0, 7 }, _ => true, out locked).Count);
        AssertEqual(2, locked.Count);
    }

    /// <summary>What the space scanner reads (MeteorShowerEvent.StatesInstance.TimeUntilNextShower while the shower travels).</summary>
    private static double TimeUntilShower(double eventStartCycles, double travelSeconds, double nowSeconds)
        => Math.Max(0.0, eventStartCycles * 600.0 + travelSeconds - nowSeconds);

    private static void ShowerKeepsItsDistance()
    {
        const double start = 800.0, travel = 6000.0, now = 800.5 * 600.0;
        double without = TimeUntilShower(start, travel, now);
        AssertEqual(5700.0, without);
        foreach (double pause in new[] { 0.5, 600.0, 1800.0, 60000.0 })
        {
            double moved = WorldTimelineShiftRules.ShiftCycleStamp(start, pause);
            AssertNear(without, TimeUntilShower(moved, travel, now + pause), 1e-6);
        }
        // Without the shift the scanner turns green before the shower is there.
        AssertEqual(0.0, TimeUntilShower(start, travel, now + 6000.0));
        // Two pauses (or a save in the middle of one) add up.
        AssertNear(WorldTimelineShiftRules.ShiftCycleStamp(start, 900.0),
            WorldTimelineShiftRules.ShiftCycleStamp(WorldTimelineShiftRules.ShiftCycleStamp(start, 600.0), 300.0), 1e-9);
    }

    private static void PausedPipeWorlds()
    {
        var seen = new HashSet<(ulong, ulong, ulong, ulong)>();
        for (int id = 0; id < 255; id++)
        {
            var mask = ConduitPausedCellRules.MarkPaused(default, id);
            AssertTrue(seen.Add(mask));
            AssertTrue(mask == ConduitPausedCellRules.MarkPaused(mask, id));
            AssertTrue(mask == ConduitPausedCellRules.MarkPaused(mask, 255));
        }
        AssertTrue(!seen.Contains(default));
        var low = ConduitPausedCellRules.MarkPaused(default, 0);
        AssertTrue(low != ConduitPausedCellRules.MarkPaused(low, 64));
    }

    private static void PausedPipeCells()
    {
        AssertEqual(ConduitCellSend.Reliable, ConduitPausedCellRules.Decide(paused: true, changedVsShadow: true, force: false));
        AssertEqual(ConduitCellSend.Reliable, ConduitPausedCellRules.Decide(true, true, true));
        AssertEqual(ConduitCellSend.No, ConduitPausedCellRules.Decide(true, false, false));
        AssertEqual(ConduitCellSend.No, ConduitPausedCellRules.Decide(true, false, true)); // nothing repeats it
        AssertEqual(ConduitCellSend.Unreliable, ConduitPausedCellRules.Decide(false, true, false));
        AssertEqual(ConduitCellSend.Unreliable, ConduitPausedCellRules.Decide(false, false, true));
        AssertEqual(ConduitCellSend.No, ConduitPausedCellRules.Decide(false, false, false));

        // A pipe the client never looked at: its shadow is empty, so the first look sends it; the second finds nothing new.
        var shadow = new ConduitSlotState();
        var pipe = new ConduitSlotState { Element = 1836671383, Mass = 10f, Temperature = 300f };
        AssertTrue(ConduitFreezeRules.Compare(shadow, pipe, fine: false) != ConduitSlotChange.None);
        AssertTrue(ConduitFreezeRules.Compare(pipe, pipe, fine: false) == ConduitSlotChange.None);
    }

    private static void FlyingInteriors()
    {
        var flying = new[]
        {
            new FlyingInterior(20, "a", null),   // a's rocket on its way to a point of interest
            new FlyingInterior(21, null, "a"),   // coming back from one
            new FlyingInterior(22, "a", "b"),    // from a's planet to b's
            new FlyingInterior(23, "b", "a"),    // and the other way
            new FlyingInterior(24, null, null),  // between planets nobody owns
            new FlyingInterior(25, "", ""),
        };
        // a leaves, b stays: 22 can land on b's running planet; 23 would wait above a's frozen one until its crew starves.
        AssertEqual("20,21,23", Join(FlyingInteriorRules.FreezeWith("a", flying, key => key == "b")));
        AssertEqual("20,21,22,23", Join(FlyingInteriorRules.FreezeWith("a", flying, _ => false)));
        AssertEqual("22", Join(FlyingInteriorRules.FreezeWith("b", flying, key => key == "a")));
        AssertEqual("", Join(FlyingInteriorRules.FreezeWith("", flying, _ => false)));
        AssertEqual("", Join(FlyingInteriorRules.FreezeWith("a", null, _ => false)));

        // 24 and 25: frozen with a planet that was given up since, or sent elsewhere; nobody in particular would wake them.
        AssertEqual("20,21,22,23,24,25", Join(FlyingInteriorRules.ResumeWith("a", flying)));
        AssertEqual("22,23,24,25", Join(FlyingInteriorRules.ResumeWith("b", flying)));
        AssertEqual("", Join(FlyingInteriorRules.ResumeWith(null, flying)));
        AssertEqual("20,21,22,23", Join(flying.Where(f => f.HasOwner).Select(f => f.WorldId))); // a server start freezes these
    }

    private static void SessionEndSettlesPauses()
    {
        var model = new WorldTimelineModel();
        AssertTrue(model.PauseWorld(0, WorldPauseReason.Player, globalTime: 1000.0, seedActiveSeconds: 1000.0));

        // The session ends at 1300: resumed first, and the timers that waited go back with the time they had left...
        AssertTrue(model.ResumeWorld(0, WorldPauseReason.Player | WorldPauseReason.Offline | WorldPauseReason.Host, 1300.0, out double shift));
        AssertEqual(300.0, shift);
        var (_, timers) = WorldTimelineShiftRules.PlanSchedulerResume(
            Array.Empty<(double, bool, bool)>(), new[] { (1040.0, 0.0, false, false), (1250.0, 5.0, true, false) }, 1300.0, shift);
        AssertEqual("1340,1305", string.Join(",", timers));

        // ...and a session opened a cycle later finds nothing paused: the time played alone is not taken for a pause.
        AssertEqual(0, model.GetPausedWorldIds().Count);
        AssertTrue(!model.ResumeWorld(0, WorldPauseReason.Player | WorldPauseReason.Offline | WorldPauseReason.Host, 1900.0, out double again));
        AssertEqual(0.0, again);
        AssertTrue(model.PauseWorld(0, WorldPauseReason.Player, 1900.0));
        AssertTrue(model.ResumeWorld(0, WorldPauseReason.Player, 1910.0, out double next));
        AssertEqual(10.0, next);
    }

    private static void LateStampShift()
    {
        // Bagged at 900, checkpoint at 1000, rolled back at 4000 and paused until 4200: 3200 s are owed, 100 s have passed.
        AssertEqual(4100.0, WorldTimelineShiftRules.ShiftRestoredStamp(900.0, owed: 3200.0, now: 4200.0));
        // Set just now because nothing was saved: it stays now.
        AssertEqual(4200.0, WorldTimelineShiftRules.ShiftRestoredStamp(4200.0, owed: 3200.0, now: 4200.0));
    }

    private static string Join(IEnumerable<int> ids) => string.Join(",", ids);
    private static void AssertTrue(bool cond, string? msg = null) { if (!cond) throw new Exception(msg ?? "Expected true"); }
    private static void AssertNear(double expected, double actual, double tolerance)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new Exception($"Expected '{expected}', got '{actual}'");
    }
    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Expected '{expected}', got '{actual}'");
    }
}
