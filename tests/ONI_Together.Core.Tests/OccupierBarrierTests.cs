using System.Collections.Generic;
using Shared.SharedUniverse;
using Shared.Sync;

static class OccupierBarrierTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("occupier: dry and gas barriers precede wet barriers, stable order and callbacks", TwoPass),
        ("occupier: replay does not requeue; level reset forgets pending callbacks", Replay),
        ("swap: native regions overlap the swap even if their sampled world id is missing", Regions),
    };

    static void TwoPass()
    {
        var q = new OccupierPropertyQueue();
        var sent = new List<(int Cell, byte Properties, int Callback)>();
        Check.True(q.TryBuffer(41, 6, 91));  // upper, trapped magma
        Check.True(q.TryBuffer(40, 2, -1));  // lower, vacuum
        Check.True(q.TryBuffer(42, 2, 92));  // liquid with zero mass
        Check.True(q.TryBuffer(43, 2, 93));  // positive liquid
        Check.True(q.TryBuffer(44, 10, 94)); // gas
        Check.True(q.TryBuffer(41, 2, 95));  // same cell, independent callback
        Check.False(q.TryBuffer(45, 8, 96));
        q.Flush(c => c == 41 || c == 43, (c, p, cb) => sent.Add((c, p, cb)));
        Check.Sequence(new (int, byte, int)[] {
            (40, 2, -1), (42, 2, 92), (44, 10, 94), (41, 6, 91), (43, 2, 93), (41, 2, 95)
        }, sent);
    }

    static void Replay()
    {
        var q = new OccupierPropertyQueue();
        q.TryBuffer(7, 2, 11);
        q.Clear();
        q.TryBuffer(8, 2, 12);
        int count = 0;
        void Send(int cell, byte props, int callback)
        {
            Check.Equal(12, callback);
            Check.False(q.TryBuffer(cell, props, callback));
            q.Flush(_ => true, Send);
            count++;
        }
        q.Flush(_ => false, Send);
        q.Flush(_ => true, Send);
        Check.Equal(1, count);
    }

    static void Regions()
    {
        var w = new WorldRect(0, 100, 30, 100, 60);
        Check.True(w.IntersectsRegion(100, 30, 200, 90));
        Check.True(w.IntersectsRegion(0, 0, 101, 31));
        Check.False(w.IntersectsRegion(0, 0, 100, 90));
        Check.False(w.IntersectsRegion(200, 30, 300, 90));
        Check.False(w.IntersectsRegion(100, 90, 200, 120));
    }
}
