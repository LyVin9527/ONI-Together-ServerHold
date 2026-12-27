using Shared.SharedUniverse;
using Shared.Sync;

internal static class SpaceSyncFixTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("fog deduper clears only swapped world rect", FogDeduperClearsOnlyRect),
        ("fog deduper broadcasts when innerRadius expands at same radius", FogDeduperInnerRadiusExpansion),
        ("late dig event does not destroy newer meteor deposit", LateDigEventRejectedAfterNewerCell),
        ("fresh dig event accepted and blocks older cell updates", FreshDigEventAcceptedAndBlocksStale),
        ("legacy zero-frame dig event stays accepted", LegacyZeroFrameDigAccepted),
        ("flying rocket interior owner and manual pause follow departure planet", FlyingInteriorManualPauseRules),
        ("frozen rocket interior holds traveler and craft simulation ticks", FrozenRocketInteriorHoldsSimulation),
        ("rocket flight visual timestamps skip time spent frozen", FrozenRocketFlightTimestampsShiftOnResume),
    };

    private static void FogDeduperClearsOnlyRect()
    {
        var d = new FogRevealDeduper();
        Assert(d.ShouldBroadcast(148, 300, 30, 20f), "first w0 reveal should broadcast");
        Assert(d.ShouldBroadcast(1171, 330, 30, 20f), "first w4 reveal should broadcast");
        Assert(!d.ShouldBroadcast(148, 300, 30, 20f), "duplicate w0 reveal should be suppressed");

        int cleared = d.ClearRect(0, 0, 240, 380);
        Assert(cleared == 1, $"expected 1 cleared entry in w0, got {cleared}");
        Assert(d.Count == 1, $"expected 1 entry remaining in w4, got {d.Count}");
        Assert(d.ShouldBroadcast(148, 300, 30, 20f), "w0 reveal after live swap must broadcast again");
        Assert(!d.ShouldBroadcast(1171, 330, 30, 20f), "w4 entry outside swapped rect must stay deduplicated");
    }

    private static void FogDeduperInnerRadiusExpansion()
    {
        var d = new FogRevealDeduper();
        Assert(d.ShouldBroadcast(50, 60, 10, 2f), "initial reveal");
        Assert(!d.ShouldBroadcast(50, 60, 10, 2f), "same inner radius suppressed");
        Assert(!d.ShouldBroadcast(50, 60, 10, 1f), "smaller inner radius suppressed");
        Assert(d.ShouldBroadcast(50, 60, 10, 8f), "larger inner radius at same radius must broadcast");
        Assert(!d.ShouldBroadcast(50, 60, 10, 8f), "repeat after expansion suppressed");
    }

    private static void LateDigEventRejectedAfterNewerCell()
    {
        var f = new CellOrderFilter();
        f.Reset(16);
        Assert(f.Accept(5, 105), "new meteor regolith at frame 105 accepted");
        Assert(!f.TryAcceptEvent(5, 100), "late dig from frame 100 must be rejected when frame 105 already applied");
        Assert(f.StaleEvents == 1, $"expected StaleEvents=1, got {f.StaleEvents}");
        Assert(f.FrameOf(5) == 105, $"frame floor must remain 105, got {f.FrameOf(5)}");
    }

    private static void FreshDigEventAcceptedAndBlocksStale()
    {
        var f = new CellOrderFilter();
        f.Reset(16);
        Assert(f.Accept(7, 100), "pre-dig solid at frame 100");
        Assert(f.TryAcceptEvent(7, 100), "fresh dig at frame 100 must be accepted");
        Assert(f.FrameOf(7) == 102, $"dig floor must advance to 102, got {f.FrameOf(7)}");
        Assert(!f.TryAcceptEvent(7, 100), "duplicate dig at same frame rejected");
        Assert(!f.Accept(7, 101), "pre-dig cell update at frame 101 dropped");
        Assert(f.Accept(7, 102), "post-dig cell update at frame 102 accepted");
    }

    private static void LegacyZeroFrameDigAccepted()
    {
        var f = new CellOrderFilter();
        f.Reset(16);
        Assert(f.Accept(3, 50), "cell at frame 50");
        Assert(f.TryAcceptEvent(3, 0), "legacy frame 0 event accepted");
        Assert(f.FrameOf(3) == 50, "frame 0 event does not clobber existing floor");
    }

    private static void FlyingInteriorManualPauseRules()
    {
        var flying = new[]
        {
            new FlyingInterior(16, "guid:alice", null),
            new FlyingInterior(17, "guid:alice", "guid:bob"),
            new FlyingInterior(18, null, "guid:alice"),
            new FlyingInterior(19, "guid:bob", "guid:alice"),
            new FlyingInterior(20, null, null),
        };
        Assert(FlyingInteriorRules.OwnerOf(flying[0]) == "guid:alice", "departure owner wins");
        Assert(FlyingInteriorRules.OwnerOf(flying[1]) == "guid:alice", "departure owner wins over destination");
        Assert(FlyingInteriorRules.OwnerOf(flying[2]) == "guid:alice", "destination owner fallback when departing unclaimed");
        Assert(FlyingInteriorRules.OwnerOf(flying[3]) == "guid:bob", "bob owns rocket he launched");
        Assert(FlyingInteriorRules.OwnerOf(flying[4]) == null, "unowned between unclaimed planets");

        var alicePaused = FlyingInteriorRules.PauseWith("guid:alice", flying);
        Assert(alicePaused.Count == 3 && alicePaused.Contains(16) && alicePaused.Contains(17) && alicePaused.Contains(18),
            "pausing alice pauses her launched rockets and unclaimed->alice rocket, not bob's");
        var bobPaused = FlyingInteriorRules.PauseWith("guid:bob", flying);
        Assert(bobPaused.Count == 1 && bobPaused[0] == 19, "pausing bob pauses only bob's rocket");
    }

    private static void FrozenRocketInteriorHoldsSimulation()
    {
        Assert(!FlyingInteriorRules.ShouldRunRocketSimulation(interiorWorldPaused: true),
            "traveler, 1 s craft, and 4 s arrival ticks must stop with a frozen interior");
        Assert(FlyingInteriorRules.ShouldRunRocketSimulation(interiorWorldPaused: false),
            "rocket simulation must resume when its interior unfreezes");
    }

    private static void FrozenRocketFlightTimestampsShiftOnResume()
    {
        AssertNear(94.25f, FlyingInteriorRules.ShiftFlightTimestamp(34.25f, 60.0),
            "flight shader stamp must move by the local frozen duration");
        AssertNear(60f, FlyingInteriorRules.ShiftFlightTimestamp(0f, 60.0),
            "a zero scene-time stamp still skips the frozen interval");
        AssertNear(34.25f, FlyingInteriorRules.ShiftFlightTimestamp(34.25f, 0.0),
            "zero pause duration does not change a stamp");
        AssertNear(34.25f, FlyingInteriorRules.ShiftFlightTimestamp(34.25f, double.NaN),
            "invalid pause duration is ignored");
    }

    private static void AssertNear(float expected, float actual, string msg)
    {
        if (System.Math.Abs(expected - actual) > 0.001f)
            throw new System.Exception($"{msg}; expected {expected}, got {actual}");
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond)
            throw new System.Exception(msg);
    }
}
