using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shared.SharedUniverse;
using static Protocol28WorldTimelineTests;

internal static class OwnerClusterTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("owner rollback: launch restores home, cabin, crew, module refs and leaves other player live", Launch),
        ("owner rollback: landing restores flying ship, excludes unrelated ships at the same coordinates", Land),
        ("owner rollback: all three simulation layers and mail checks cover each cabin", Layers),
        ("owner rollback: duplicant crosses owner boundary in either direction", CrewCrossing),
        ("owner rollback: foreign landing, launch or picked-up module blocks splice", RocketCrossing),
        ("owner rollback: created, destroyed, moved, reused or overlapping cabin fails closed", Layout),
        ("owner rollback: unmanned module retrofit and return from POI", Retrofit),
        ("owner rollback: invalid module and door references are rejected", BadReferences),
    };

    private static readonly WorldRect Home = new WorldRect(0, 0, 0, 8, 8);
    private static readonly WorldRect Other = new WorldRect(4, 8, 0, 8, 8);
    private static readonly WorldRect Cabin = new WorldRect(16, 16, 0, 8, 8);

    private static SaveLoadRootRecord Record(string tag, int id, int x, int state, params string[] components)
    {
        var record = MakeEntity(tag, x, x < 0 ? -1 : 2, id);
        foreach (string component in components)
            record.Components.Add(new SaveComponentBlob { TypeName = component, RawBytes = BitConverter.GetBytes(state) });
        return record;
    }

    private static RocketSave Map()
    {
        var map = new RocketSave();
        map.Planets.UnionWith(new[] { 0, 4 });
        foreach (var world in new[] { Home, Other, Cabin }) map.Worlds.Add(world.WorldId, world);
        return map;
    }

    private static (RocketSave Map, byte[] Bytes) Snapshot(int state, int moduleX, int crewX, int departure = 0)
    {
        var map = Map();
        var craft = new SavedRocket { Id = 200, Interior = Cabin, Modules = { 201, 202 } };
        var command = MakeRocketDoor("Command", moduleX, moduleX < 0 ? -1 : 2, 201, 16);
        command.Components.Add(new SaveComponentBlob { TypeName = "RocketModuleCluster", RawBytes = BitConverter.GetBytes(state) });
        var engine = Record("Engine", 202, moduleX, state, "RocketModuleCluster");
        var pad = Record("Pad", 203, 3, state, "LaunchPad");
        var parts = new Dictionary<int, SaveLoadRootRecord> { [201] = command, [202] = engine, [203] = pad };
        map.LinkRocket(craft, parts, departure == 0 ? 203 : -1, departure);
        var remote = new SavedRocket { Id = 300, Modules = { 301 } };
        var pilot = Record("Auto", 301, -1, state, "RoboPilotModule", "RocketModuleCluster");
        parts.Add(301, pilot);
        map.LinkRocket(remote, parts, -1, 4);
        var ship = Record("Clustercraft", 200, 0, state, "Clustercraft", "WorldInventory", "RocketClusterDestinationSelector");
        ship.Components.Add(new SaveComponentBlob { TypeName = "WorldContainer", RawBytes = BitConverter.GetBytes(16) });
        ship.Components.Add(new SaveComponentBlob { TypeName = "CraftModuleInterface", RawBytes = BitConverter.GetBytes(201) });
        return (map, BuildSyntheticSave(24, 8, state, state, new[]
        {
            ship, command, engine, pad, pilot, Record("Clustercraft", 300, 0, state, "Clustercraft"),
            Record("Minion", 101, crewX, state, "MinionIdentity"),
            Record("MinionAssignablesProxy", 102, 0, 101, "MinionAssignablesProxy"),
            Record("Tile", 401, 2, state, "BuildingComplete"), Record("Tile", 402, 10, state, "BuildingComplete"),
            Record("Tile", 403, 18, state, "BuildingComplete"),
            Record("StarmapHexCellInventory", 404, 0, state, "StarmapHexCellInventory"),
        }));
    }

    private static OwnerCluster Resolve(RocketSave live, RocketSave hist) => OwnerCluster.Resolve(Home, live, hist, 24, 8);

    private static SingleWorldSpliceResult Splice((RocketSave Map, byte[] Bytes) live, (RocketSave Map, byte[] Bytes) hist)
    {
        var options = new SingleWorldSpliceOptions { TargetWorld = Home, Cluster = Resolve(live.Map, hist.Map), MinNewInstanceId = 500000 };
        return SingleWorldSaveSplicer.Splice(live.Bytes, hist.Bytes, options);
    }

    private static void Verify(int historicalX, int historicalCrew, int liveX, int liveCrew)
    {
        var live = Snapshot(22, liveX, liveCrew);
        var hist = Snapshot(11, historicalX, historicalCrew);
        var result = Splice(live, hist);
        Check(result.Success, result.Error);
        Check(result.SplicedSimCells == 128 && result.OutputMaxInstanceId >= 500000, "two complete grids and unique ID floor");
        Check(result.DeduplicatedInstanceIds == 0 && result.ReplacedEntityCount == 8, "exact root set with original IDs");
        var doc = SingleWorldSaveSplicer.Parse(result.OutputSaveBytes);
        var records = doc.Ksav.Groups.SelectMany(g => g.Records).ToDictionary(r => BitConverter.ToInt32(r.FindComponent("KPrefabID")!.RawBytes, 0));
        int Field(int id, string component) => BitConverter.ToInt32(records[id].FindComponent(component)!.RawBytes, 0);
        for (int y = 0; y < 8; y++)
        for (int x = 0; x < 24; x++)
        {
            int offset = SimSaveSection.HeaderSize + ((y + 1) * doc.SimSave.SimWidth + x + 1) * SimSaveSection.BytesPerCellMain;
            Check(BitConverter.ToInt32(doc.SimSave.RawBytes, offset) == (Other.ContainsTile(x, y) ? 22 : 11), "wrong SIMSAVE tile");
        }
        Check(records[101].PosX == historicalCrew && Field(102, "MinionAssignablesProxy") == 101, "crew/proxy");
        Check(Field(200, "CraftModuleInterface") == 201 && Field(201, "ClustercraftExteriorDoor") == 16, "craft/door refs");
        Check(records[201].PosX == historicalX && records[202].PosX == historicalX && Field(203, "LaunchPad") == 11, "module stack/pad");
        Check(Field(200, "Clustercraft") == 11 && Field(200, "RocketClusterDestinationSelector") == 11 && Field(200, "WorldInventory") == 11, "ship state");
        Check(Field(401, "BuildingComplete") == 11 && Field(403, "BuildingComplete") == 11, "home/cabin buildings");
        Check(Field(402, "BuildingComplete") == 22 && Field(300, "Clustercraft") == 22 && Field(301, "RoboPilotModule") == 22, "other player");
        Check(Field(404, "StarmapHexCellInventory") == 22, "shared hex inventory must stay live");
    }

    private static void Launch() => Verify(3, 2, -1, 18);
    private static void Land() => Verify(-1, 18, 3, 2);

    private static void Layers()
    {
        var live = Snapshot(2, -1, 18);
        var hist = Snapshot(1, 3, 2);
        var now = SingleWorldSaveSplicer.Parse(live.Bytes);
        var then = SingleWorldSaveSplicer.Parse(hist.Bytes);
        var checkedIds = new List<int>();
        var options = new SingleWorldSpliceOptions
        {
            TargetWorld = Home,
            Cluster = Resolve(live.Map, hist.Map),
            ValidatePodMailConflict = (_, _, _, _, id) => { checkedIds.Add(id); return null; },
        };
        void Fill(SimSaveSection section, byte value) =>
            Array.Fill(section.RawBytes, value, SimSaveSection.HeaderSize, section.RawBytes.Length - SimSaveSection.HeaderSize);
        Fill(now.SimSave, 2);
        Fill(then.SimSave, 1);
        var result = SingleWorldSaveSplicer.SpliceDocuments(now, then, options);
        Check(result.Success, result.Error);
        Check(checkedIds.SequenceEqual(new[] { 0, 16 }), "mail check skipped an interior");
        var sim = SingleWorldSaveSplicer.Parse(result.OutputSaveBytes).SimSave;
        int offset = SimSaveSection.HeaderSize;
        foreach (int stride in new[] { SimSaveSection.BytesPerCellMain, SimSaveSection.BytesPerCellDisease, SimSaveSection.BytesPerCellBackwall })
        for (int y = -1; y <= 8; y++)
        for (int x = -1; x <= 24; x++)
        for (int i = 0; i < stride; i++)
            Check(sim.RawBytes[offset++] == (Home.ContainsTile(x, y) || Cabin.ContainsTile(x, y) ? 1 : 2), "foreign tile or border changed");
        Check(offset == sim.RawBytes.Length, "layer sizes");
    }

    private static void CrewCrossing()
    {
        var inside = Snapshot(1, -1, 18);
        var outside = Snapshot(2, 3, 10);
        Check(Splice(inside, outside).ConflictReport.HasConflict, "incoming");
        Check(Splice(outside, inside).ConflictReport.HasConflict, "outgoing");
    }

    private static void RocketCrossing()
    {
        var home = Snapshot(1, 3, 2);
        var outside = Snapshot(2, 10, 18);
        Refused(() => Resolve(outside.Map, home.Map));
        Refused(() => Resolve(home.Map, outside.Map));
        var reused = Snapshot(2, -1, 18);
        reused.Map.Crafts[200].NetId = 22;
        home.Map.Crafts[200].NetId = 33;
        Refused(() => Resolve(reused.Map, home.Map));
        var flight = Snapshot(2, -1, 18, departure: 4);
        Refused(() => Resolve(flight.Map, home.Map));
        flight.Map.Crafts[200].OriginWorld = 0;
        flight.Map.Crafts[200].LaunchWorlds.Add(4);
        Refused(() => Resolve(flight.Map, home.Map));
        flight.Map.Crafts[200].LaunchWorlds.Insert(0, 0);
        Check(Resolve(flight.Map, home.Map).HasRockets, "first key precedes last departure");
        flight.Map.Crafts[200].LaunchWorlds.Clear();
        flight.Map.Crafts[300].Modules.Remove(301);
        flight.Map.Crafts[200].Modules.Add(301);
        Check(Splice(flight, home).ConflictReport.HasConflict, "foreign module");
    }

    private static void Layout()
    {
        var home = Snapshot(1, 3, 2).Map;
        var missing = Map();
        missing.Worlds.Remove(16);
        Refused(() => Resolve(missing, home));
        Refused(() => Resolve(home, missing));
        var moved = Snapshot(2, -1, 18).Map;
        moved.Worlds[16] = new WorldRect(16, 17, 0, 7, 8);
        Refused(() => Resolve(home, moved));
        moved.Worlds[16] = Cabin;
        moved.Worlds[17] = new WorldRect(17, 17, 0, 7, 8);
        Refused(() => Resolve(home, moved));
        moved.Worlds.Remove(17);
        moved.Crafts.Remove(200);
        moved.Crafts.Add(400, new SavedRocket { Id = 400, OriginWorld = 0, Interior = Cabin });
        Refused(() => Resolve(home, moved));
    }

    private static void Retrofit()
    {
        var live = Map();
        var hist = Map();
        live.Crafts.Add(2, new SavedRocket { Id = 2, OriginWorld = 0, Modules = { 20, 21 } });
        hist.Crafts.Add(2, new SavedRocket { Id = 2, OriginWorld = 0, Modules = { 20 } });
        var plan = Resolve(live, hist);
        Check(plan.HasRockets && plan.Worlds.Count == 1, "robot ship still forces reload");
        var returning = Snapshot(2, -1, 18, departure: -1);
        var home = Snapshot(1, 3, 2);
        Check(Splice(returning, home).Success, "same ship on a return leg");
        Check(!Resolve(Map(), Map()).HasRockets, "no ship permits live swap");
    }

    private static void BadReferences()
    {
        var craft = new SavedRocket { Id = 3, Interior = Cabin, Modules = { 20 } };
        var parts = new Dictionary<int, SaveLoadRootRecord>();
        Refused(() => Map().LinkRocket(craft, parts, -1, 0));
        parts[20] = Record("Command", 20, 3, 17, "RocketModuleCluster", "ClustercraftExteriorDoor");
        Refused(() => Map().LinkRocket(craft, parts, -1, 0));
    }

    private static void Refused(System.Action act)
    {
        try { act(); }
        catch (InvalidDataException) { return; }
        throw new Exception("unsafe owner rollback accepted");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
