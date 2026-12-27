using Shared.Sync;

static class ConduitOutputTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("pipes: bridge/pump output appears immediately unless a cardinal neighbour actually moves into it", Outputs),
        ("pipes: direction helper rejects row wrap, zero mass, wrong direction and diagonals", Edges),
        ("pipes: empty sources cannot replay the previous ball after a pulse or late reliable drain", EmptySource),
        ("pipes: reliable transitions cover stops and drains, not steady loops or new flows", Transitions),
        ("pipes: a moving mid-tick refill leaves the start mass alone", Refill),
        ("pipes: pause XOR touches only changed worlds across all four mask words", PauseDelta),
    };

    const byte Down = 1, Left = 2, Right = 4, Up = 8;
    const int Width = 10, Cell = 55;

    static void Outputs()
    {
        const float eps = ConduitFreezeRules.LocalChangeEpsilonKg;
        Check.True(ConduitFreezeRules.IsEmptyArrival(true, true, true, 0, 10f, 0f));
        Check.True(ConduitFreezeRules.IsEmptyArrival(true, true, true, 0, 1f, eps));
        Check.False(ConduitFreezeRules.IsEmptyArrival(true, true, true, 0, eps, 0f));
        Check.False(ConduitFreezeRules.IsEmptyArrival(true, true, true, 0, 1f, 0.1f));
        Check.False(ConduitFreezeRules.IsEmptyArrival(true, true, true, Right, 1f, 0f));
        Check.False(ConduitFreezeRules.IsEmptyArrival(true, true, false, 0, 1f, 0f));
        Check.False(ConduitFreezeRules.IsEmptyArrival(true, false, true, 0, 1f, 0f));
        Check.False(ConduitFreezeRules.IsEmptyArrival(false, true, true, 0, 1f, 0f));

        int[] neighbours = new int[5];
        int count = ConduitFreezeRules.FineNeighborhood(Cell, Width, 10, neighbours);
        float InitialMass(int source, byte direction, float moved)
        {
            for (int i = 1; i < count; i++)
                if (neighbours[i] == source && ConduitFreezeRules.FlowsInto(source, Cell, Width, direction, moved))
                    return 0f;
            return 10f;
        }
        Check.Equal(10f, InitialMass(-1, 0, 0f)); // bridge: no adjacent source
        Check.Equal(10f, InitialMass(54, Left, 10f));
        Check.Equal(10f, InitialMass(54, Right, 0f));
        Check.Equal(0f, InitialMass(54, Right, 10f));
        Check.Equal(0f, InitialMass(56, Left, 1f));
        Check.Equal(0f, InitialMass(65, Down, 1f));
        Check.Equal(0f, InitialMass(45, Up, 1f));
    }

    static void Edges()
    {
        Check.False(ConduitFreezeRules.FlowsInto(49, 50, Width, Right, 1f));
        Check.False(ConduitFreezeRules.FlowsInto(50, 49, Width, Left, 1f));
        Check.False(ConduitFreezeRules.FlowsInto(54, Cell, Width, Right, 0f));
        Check.False(ConduitFreezeRules.FlowsInto(54, Cell, Width, 0, 1f));
        Check.False(ConduitFreezeRules.FlowsInto(54, Cell, Width, Up, 1f));
        Check.False(ConduitFreezeRules.FlowsInto(44, Cell, Width, Up, 1f));
        Check.False(ConduitFreezeRules.FlowsInto(-1, 9, Width, Up, 1f));
    }

    static void EmptySource()
    {
        Check.False(ConduitFreezeRules.ClearFlowAtFrameStart(10f, false));
        Check.False(ConduitFreezeRules.ExpiredOutflow(0f, 10, 10)); // A -> B still visible on N
        Check.True(ConduitFreezeRules.ClearFlowAtFrameStart(0f, false)); // N+1 starts empty
        Check.True(ConduitFreezeRules.ExpiredOutflow(0f, 10, 11)); // late drain or network rebuild
        Check.False(ConduitFreezeRules.ExpiredOutflow(10f, 10, 11)); // refilled steady loop
        Check.False(ConduitFreezeRules.ClearFlowAtFrameStart(0.001f, false));
        Check.True(ConduitFreezeRules.ClearFlowAtFrameStart(10f, true));
    }

    static void Transitions()
    {
        Check.True(ConduitFreezeRules.NeedsReliableTransition(Right, 10f, 0, 10f));
        Check.True(ConduitFreezeRules.NeedsReliableTransition(Right, 0f, 0, 0f));
        Check.True(ConduitFreezeRules.NeedsReliableTransition(0, 0.001f, 0, 0f));
        Check.True(ConduitFreezeRules.NeedsReliableTransition(Right, 10f, Right, 0f));
        Check.False(ConduitFreezeRules.NeedsReliableTransition(Right, 10f, Right, 10f));
        Check.False(ConduitFreezeRules.NeedsReliableTransition(0, 0f, Right, 10f));
        Check.False(ConduitFreezeRules.NeedsReliableTransition(0, 0f, 0, 0f));
    }

    static void Refill()
    {
        Check.False(ConduitFreezeRules.ShouldSyncInitialContents(true, true, false, Right, 7, 10f, 7, 2f));
        Check.False(ConduitFreezeRules.ShouldSyncInitialContents(true, false, false, Right, 7, 10f, 0, 0f));
        Check.True(ConduitFreezeRules.ShouldSyncInitialContents(true, true, false, 0, 7, 10f, 0, 0f));
        Check.True(ConduitFreezeRules.ShouldSyncInitialContents(false, true, false, Right, 7, 10f, 7, 2f));
    }

    static void PauseDelta()
    {
        for (int id = 0; id < 255; id++)
        {
            var before = ConduitPausedCellRules.MarkPaused(default, (id + 1) % 255);
            var after = ConduitPausedCellRules.MarkPaused(before, id);
            var changed = ConduitPausedCellRules.ChangedMask(before, after);
            Check.Equal(changed, ConduitPausedCellRules.ChangedMask(after, before));
            Check.Equal(default, ConduitPausedCellRules.ChangedMask(before, before));
            for (int other = -1; other <= 255; other++)
                Check.Equal(other == id, ConduitPausedCellRules.Contains(changed, other));
        }
        var w0 = ConduitPausedCellRules.MarkPaused(default, 0);
        var w129 = ConduitPausedCellRules.MarkPaused(default, 129);
        var delta = ConduitPausedCellRules.ChangedMask(w0, w129);
        Check.True(ConduitPausedCellRules.Contains(delta, 0));
        Check.True(ConduitPausedCellRules.Contains(delta, 129));
        Check.False(ConduitPausedCellRules.Contains(delta, 4));
    }
}
