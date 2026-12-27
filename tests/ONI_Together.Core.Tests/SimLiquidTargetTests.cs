using System.Collections.Generic;
using Shared.Sync;

static class SimLiquidTargetTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("liquid: pending two-cell door lifts falling magma to (171,43), not the left membrane", Door),
        ("liquid: dig, non-solid and zero-mass replacements cancel a pending solid", Replacement),
        ("liquid: only bit 2 sets/clears the pending barrier; it is independent of solid", Properties),
        ("liquid: native confirmation, two-frame expiry, renewal and level cleanup", Generations),
        ("liquid: ceiling fallback requires a compatible orthogonal neighbour in the same world", Ceiling),
        ("liquid: sealed landing retains particle, retry deposits its mass exactly once", Retry),
    };

    const int Width = 256, Lower = 41 * Width + 171, Upper = Lower + Width, Top = Upper + Width;
    const ushort Magma = 7;

    sealed class Map
    {
        public readonly HashSet<int> Solid = new(), Barrier = new();
        public readonly Dictionary<int, ushort> Contents = new();
        public readonly SimLiquidTargetRules Rules;

        public Map()
        {
            Rules = new SimLiquidTargetRules(
                c => c < 0 || c >= 46 * Width ? -1 : c < 44 * Width ? 0 : 1,
                Solid.Contains, Barrier.Contains, (c, el) => !Contents.TryGetValue(c, out ushort here) || here == el);
        }

        public int Land(int cell) => Rules.ResolveBlockedLiquidCell(cell, Width);
        public int Add(int cell) => Rules.ResolveAddition(cell, Width, Magma);
    }

    static void Door()
    {
        var m = new Map();
        m.Barrier.Add(Lower - 1);
        m.Contents[Top] = Magma;
        Check.Equal(Lower, m.Land(Lower));
        m.Rules.Replace(Lower, true, 100f);
        Check.Equal(Upper, m.Add(Lower));
        m.Rules.Replace(Upper, true, 100f);
        Check.Equal(43 * Width + 171, m.Land(Lower));
        Check.Equal(Top, m.Add(Lower));
        m.Solid.UnionWith(new[] { Lower, Upper });
        m.Rules.AfterFrame();
        Check.Equal(Top, m.Land(Lower));
        m.Solid.Clear();
        Check.Equal(Lower, m.Land(Lower));
    }

    static void Replacement()
    {
        var m = new Map();
        m.Rules.Replace(Lower, true, 1f);
        m.Rules.Dig(Lower);
        Check.Equal(Lower, m.Add(Lower));
        m.Rules.Replace(Lower, true, 1f);
        m.Rules.Replace(Lower, false, 1f);
        Check.Equal(Lower, m.Add(Lower));
        m.Rules.Replace(Lower, true, 1f);
        m.Rules.Replace(Lower, true, 0f);
        Check.Equal(Lower, m.Add(Lower));
    }

    static void Properties()
    {
        var m = new Map();
        m.Rules.ChangeProperties(Lower, 8, true);
        Check.Equal(Lower, m.Land(Lower));
        m.Rules.ChangeProperties(Lower, 6, true);
        m.Rules.ChangeProperties(Lower, 4, false);
        m.Rules.Dig(Lower);
        Check.Equal(Upper, m.Land(Lower));
        m.Rules.ChangeProperties(Lower, 2, false);
        Check.Equal(Lower, m.Land(Lower));
        m.Rules.ChangeProperties(Lower, 2, true);
        m.Barrier.Add(Lower);
        m.Rules.AfterFrame();
        Check.Equal(Upper, m.Land(Lower));
        m.Barrier.Clear();
        Check.Equal(Lower, m.Land(Lower));
    }

    static void Generations()
    {
        var m = new Map();
        m.Rules.Replace(Upper, true, 1f);
        m.Rules.ChangeProperties(Lower, 2, true);
        m.Rules.AfterFrame();
        Check.Equal(Top, m.Add(Lower));
        m.Rules.ChangeProperties(Lower, 2, true);
        m.Rules.AfterFrame();
        Check.Equal(Upper, m.Add(Lower));
        m.Rules.AfterFrame();
        Check.Equal(Lower, m.Add(Lower));
        m.Rules.ChangeProperties(Lower, 2, true);
        m.Rules.Replace(Upper, true, 1f);
        m.Rules.Clear();
        Check.Equal(Lower, m.Add(Lower));
        Check.Equal(Upper, m.Add(Upper));
    }

    static void Ceiling()
    {
        var m = new Map();
        m.Solid.Add(Top);
        Check.Equal(-1, m.Land(Top)); // another world immediately above
        Check.Equal(Top - 1, m.Add(Top));
        m.Rules.ChangeProperties(Top - 1, 2, true);
        m.Contents[Top + 1] = Magma;
        Check.Equal(Top + 1, m.Add(Top));
        m.Contents[Top + 1] = 9;
        Check.Equal(Upper, m.Add(Top));
        m.Solid.Add(Upper);
        Check.Equal(-1, m.Add(Top));
        int edge = 43 * Width;
        m.Solid.Add(edge);
        Check.Equal(edge + 1, m.Add(edge));
        Check.Equal(-1, m.Add(-1));
    }

    static void Retry()
    {
        var m = new Map();
        m.Solid.Add(Top);
        m.Barrier.UnionWith(new[] { Top - 1, Top + 1, Upper });
        float particle = 60f, deposited = 0f;
        void Step()
        {
            if (m.Land(Top) < 0) return;
            Check.Equal(Top, m.Add(Top));
            deposited += particle;
            particle = 0f;
        }
        Step();
        Check.Equal(60f, particle);
        Check.Equal(0f, deposited);
        m.Solid.Clear();
        Step();
        Step();
        Check.Equal(60f, deposited);
        Check.Equal(0f, particle);
    }
}
