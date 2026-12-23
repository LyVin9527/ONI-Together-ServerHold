#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Shared.Commands;
using Shared.Helpers;

/// <summary>Audit 2026-12-22, batch 3: building, settings and the panels that show them.</summary>
internal static class AuditBatch3Tests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("AUD3 S2-06/S2-07: what an open panel does when the network changes something", PanelRefresh),
        ("AUD3 S2-03: a building's site, its removal and its completion travel on the same lane", BuildPacketsShareALane),
        ("AUD3 S2-05: 200 settings take 8 frames, in order", SettingsShareFrames),
        ("AUD3 S2-05: settings never pass a build, nor a build them", MixedCommandsKeepTheirOrder),
        ("AUD3 S2-05: an answer that fails costs no other command its answer", OneFailedAnswer),
        ("AUD3 S2-09: another player's priority does not remove a site whose build is on its way", PendingBuildProtectsItsSite),
        ("AUD3 S2-08: two players change one setting at once and end with the same value", CrossedSettingsConverge),
        ("AUD3 S2-08: an own change on its way hides nobody's change of another tag, door group or slider", SettingsByItem),
        ("AUD3 S2-12: construction sites are found by their cell", SitesByCell),
    };

    private static void PanelRefresh()
    {
        int slider = DeterministicHash.Hash32("Slider");
        SideScreenRefreshAction Decide(int hash, bool filter = false, bool geoTuner = false, bool typing = false, bool dragging = false)
            => SideScreenRefreshRules.Decide(hash, filter, geoTuner, typing, dragging);

        AssertEqual(SideScreenRefreshAction.Refresh, Decide(slider));
        AssertEqual(SideScreenRefreshAction.Refresh, Decide(0)); // a new name
        AssertEqual(SideScreenRefreshAction.Later, Decide(slider, typing: true));
        AssertEqual(SideScreenRefreshAction.Later, Decide(slider, dragging: true));
        AssertEqual(SideScreenRefreshAction.RedrawFilter, Decide(DeterministicHash.Hash32("StorageFilterAdd"), filter: true)); // not skipped
        AssertEqual(SideScreenRefreshAction.Later, Decide(slider, filter: true, dragging: true));
        AssertEqual(SideScreenRefreshAction.RedrawGeysers, Decide(DeterministicHash.Hash32("GeoTunerGeyser"), geoTuner: true));

        // State a busy corridor reports every few seconds never touches the panels, whatever the player does.
        foreach (string key in new[] { "DoorOpenState", "DoorStateComplete", "DoorLogicState", "BuildingHitPoints", "StateMachineState", "GeoTunerTimer", "GeoTunerWorked" })
        {
            foreach (bool busy in new[] { false, true })
                AssertEqual(SideScreenRefreshAction.Skip, Decide(DeterministicHash.Hash32(key), filter: busy, geoTuner: busy, typing: busy, dragging: busy));
        }
        AssertTrue(!SideScreenRefreshRules.IsStateReport(DeterministicHash.Hash32("DoorState"))); // what a player sets
    }

    /// <summary>The packets need the game's types, so their declarations are read from the source.</summary>
    private static void BuildPacketsShareALane()
    {
        string tools = Path.Combine("ONI_Together", "Networking", "Packets", "Tools");
        foreach (string file in new[]
        {
            Path.Combine(tools, "Build", "BuildPacket.cs"),
            Path.Combine(tools, "Build", "BuildCompletePacket.cs"),
            Path.Combine(tools, "Deconstruct", "DeconstructCompletePacket.cs"),
        })
        {
            string name = Path.GetFileNameWithoutExtension(file);
            var declaration = Regex.Match(File.ReadAllText(FindRepoFile(file)), @"public class " + name + @"\s*:\s*([^\r\n{]+)");
            AssertTrue(declaration.Success, $"{name} not found in {file}");
            AssertTrue(declaration.Groups[1].Value.Split(',').Any(t => t.Trim().EndsWith("IEventLanePacket", StringComparison.Ordinal)), $"{name} is not on the event lane");
        }
    }

    private static string FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, relative);
            if (File.Exists(path))
                return path;
        }
        throw new FileNotFoundException(relative);
    }

    /// <summary>Runs the queue until it is empty; "a3@1" = command 3 applied in frame 1, "j3@2" = judged in frame 2.</summary>
    private static List<string> Drain(IEnumerable<PlayerCommandKind> kinds, out int frames)
    {
        var log = new List<string>();
        var queue = new PacedCommandQueue<(int Id, PlayerCommandKind Kind), int>();
        int id = 0, frame = 0;
        foreach (var kind in kinds)
            queue.Enqueue((id++, kind));
        while (queue.Count > 0)
        {
            frame++;
            queue.Tick(frame, c => c.Kind, c => { log.Add($"a{c.Id}@{frame}"); return c.Id; }, applied => log.Add($"j{applied}@{frame}"));
            queue.Tick(frame, c => c.Kind, _ => throw new Exception("applied twice in one frame"), _ => throw new Exception("judged in the frame it was applied in"));
        }
        frames = frame;
        return log;
    }

    private static void SettingsShareFrames()
    {
        var log = Drain(Enumerable.Repeat(PlayerCommandKind.Setting, 200), out int frames);
        AssertEqual(8, frames); // 7 batches of 32 at most, the last one judged a frame later
        AssertEqual(400, log.Count);
        AssertTrue(log.Where(l => l[0] == 'a').Select(IdOf).SequenceEqual(Enumerable.Range(0, 200)));
        AssertTrue(log.Where(l => l[0] == 'j').Select(IdOf).SequenceEqual(Enumerable.Range(0, 200)));
        foreach (int id in new[] { 0, 31, 32, 199 })
            AssertEqual(FrameOf(log, 'a', id) + 1, FrameOf(log, 'j', id));
    }

    private static void MixedCommandsKeepTheirOrder()
    {
        const PlayerCommandKind S = PlayerCommandKind.Setting, B = PlayerCommandKind.Build;
        var log = Drain(new[] { S, S, B, B, S, S, S }, out int frames);
        AssertEqual("a0@1 a1@1 j0@2 j1@2 a2@2 j2@3 a3@3 j3@4 a4@4 a5@4 a6@4 j4@5 j5@5 j6@5", string.Join(" ", log));
        AssertEqual(5, frames);
    }

    private static void OneFailedAnswer()
    {
        var queue = new PacedCommandQueue<int, int>();
        for (int id = 0; id < 4; id++)
            queue.Enqueue(id);
        var judged = new List<int>();
        void Tick(int frame) => queue.Tick(frame, _ => PlayerCommandKind.Setting, id => id,
            id => { if (id == 1) throw new InvalidOperationException(); judged.Add(id); });

        Tick(1);
        try { Tick(2); throw new Exception("the failure was hidden"); }
        catch (InvalidOperationException) { }
        AssertEqual(2, queue.Count);
        Tick(3);
        AssertEqual("0,2,3", string.Join(",", judged));
        AssertEqual(0, queue.Count);

        // The player is gone in the frame a command was applied in: the others are told all the same.
        queue.Enqueue(9);
        Tick(4);
        queue.JudgeApplied(judged.Add);
        AssertEqual("0,2,3,9", string.Join(",", judged));
    }

    private static int IdOf(string entry) => int.Parse(entry.Substring(1, entry.IndexOf('@') - 1));
    private static int FrameOf(List<string> log, char what, int id) => int.Parse(log.Single(l => l.StartsWith($"{what}{id}@", StringComparison.Ordinal)).Split('@')[1]);

    private static void PendingBuildProtectsItsSite()
    {
        const int cell = 1234;
        var table = new PendingCommandTable();
        table.Reset(1);
        AssertTrue(!table.HasNewerTouching(cell, 0, PlayerCommandKind.Cancel)); // nothing on its way: a leftover may go

        table.Add(table.Allocate(), PlayerCommandKind.Build, new[] { cell }, 0.0, null);
        // The priority itself is applied (it is another aspect of the cell), but the site is not taken for a leftover.
        AssertTrue(!table.HasNewerTouching(cell, 0, PlayerCommandKind.Prioritize));
        AssertTrue(table.HasNewerTouching(cell, 0, PlayerCommandKind.Cancel));
        AssertTrue(!table.HasNewerTouching(cell + 1, 0, PlayerCommandKind.Cancel));

        var dig = new PendingCommandTable();
        dig.Reset(1);
        dig.Add(dig.Allocate(), PlayerCommandKind.Dig, new[] { cell }, 0.0, null);
        AssertTrue(dig.HasNewerTouching(cell, 0, PlayerCommandKind.Cancel)); // the same for a dig marker
        var priority = new PendingCommandTable();
        priority.Reset(1);
        priority.Add(priority.Allocate(), PlayerCommandKind.Prioritize, new[] { cell }, 0.0, null);
        AssertTrue(!priority.HasNewerTouching(cell, 0, PlayerCommandKind.Cancel)); // the own priority protects nothing
    }

    /// <summary>A sets 1 and B sets 2 at once, and each shows its own value until the host's one lane says otherwise.</summary>
    private static void CrossedSettingsConverge()
    {
        const int cell = 77;
        int slider = Part("Slider"), capacity = Part("Capacity");
        // The host applies changes (a) and in a later frame answers each and tells the other player (j), in the same order. Of
        // some settings it can read what the building has now; of the others it only knows that the change was made.
        foreach (string order in new[] { "aA jA aB jB", "aA aB jA jB", "aB jB aA jA", "aB aA jB jA" })
        foreach (bool readable in new[] { true, false })
        {
            var asked = new Dictionary<char, int> { ['A'] = 1, ['B'] = 2 };
            var shown = new Dictionary<char, int>(asked);
            var pending = new Dictionary<char, PendingCommandTable> { ['A'] = Pending(cell, slider), ['B'] = Pending(cell, slider) };
            int host = 0;
            foreach (string step in order.Split(' '))
            {
                char player = step[1], other = player == 'A' ? 'B' : 'A';
                if (step[0] == 'a')
                {
                    host = asked[player];
                    continue;
                }
                AssertTrue(pending[player].TryComplete(new CommandResult { Session = 1, Sequence = 1, Kind = PlayerCommandKind.Setting }, 0.1, out _));
                if (readable && host != asked[player]) // an answer only carries the value when it is not the one asked for
                    shown[player] = host;
                if (!pending[other].HasNewerTouching(cell, 0, PlayerCommandKind.Setting, slider))
                    shown[other] = readable ? host : asked[player];
            }
            AssertEqual($"{order} {readable}: {host} {host}", $"{order} {readable}: {shown['A']} {shown['B']}");
        }

        // Another setting of the building, or the same one elsewhere, is applied as it comes.
        var mine = Pending(cell, slider);
        AssertTrue(mine.HasNewerTouching(cell, 0, PlayerCommandKind.Setting, slider));
        AssertTrue(!mine.HasNewerTouching(cell, 0, PlayerCommandKind.Setting, capacity));
        AssertTrue(!mine.HasNewerTouching(cell + 1, 0, PlayerCommandKind.Setting, slider));
    }

    private static int Part(string setting, string text = "", int index = 0) => SettingParts.Of(DeterministicHash.Hash32(setting), text, index);

    private static void SettingsByItem()
    {
        const int cell = 77;
        // My own "take sand" is on its way: a teammate's change of sand is the older one, their change of dirt is news.
        var mine = Pending(cell, Part("StorageFilterAdd", "Sand"));
        AssertTrue(mine.HasNewerTouching(cell, 0, PlayerCommandKind.Setting, Part("StorageFilterRemove", "Sand")));
        AssertTrue(!mine.HasNewerTouching(cell, 0, PlayerCommandKind.Setting, Part("StorageFilterAdd", "Dirt")));
        AssertTrue(!mine.HasNewerTouching(cell, 0, PlayerCommandKind.Setting, Part("StorageSweepOnly")));

        // Which of several it is stands in the text of some and in the index of others...
        foreach (string name in new[] { "StorageFilterAdd", "AccessControlDefault", "AccessControlRobot", "FlatTagFilter", "MissileLauncherAmmo", "GeneticSeedForbidden", "ClusterLocHex" })
            AssertTrue(Part(name, "A") != Part(name, "B") && Part(name, "A") == Part(name, "A", 5), name);
        foreach (string name in new[] { "AccessControlMinion", "QueueToggleable", "EmptyConduitMarked", "Slider" })
            AssertTrue(Part(name, "", 1) != Part(name, "", 2) && Part(name, "", 1) == Part(name, "x", 1), name);
        // ...and for all the others these are the value.
        foreach (string name in new[] { "FilterTagString", "ArtableState", "RemoteWorkTerminalDock", "LogicBroadcastChannel", "ReceptacleEntityTag" })
            AssertEqual(Part(name, "A", 1), Part(name, "B", 2));

        // What sets it and what takes it back are one setting.
        AssertEqual(Part("AccessControlMinion", "", 7), Part("AccessControlClear", "", 7));
        AssertEqual(Part("AccessControlRobot", "ScoutRover"), Part("AccessControlRobotClear", "ScoutRover"));
        AssertEqual(Part("UprootPlant"), Part("CancelUprootPlant"));
        AssertEqual(Part("ReceptacleEntityTag", "MushBar"), Part("ReceptacleCancelRequest"));
        AssertEqual(Part("FilterElement"), Part("FilterTagString"));
        AssertTrue(SettingParts.Of(0, null, 0) != 0); // 0 would stand for every setting of the building
    }

    private static PendingCommandTable Pending(int cell, int part)
    {
        var table = new PendingCommandTable();
        table.Reset(1);
        AssertTrue(table.Add(table.Allocate(), PlayerCommandKind.Setting, new[] { cell }, 0.0, null, part));
        return table;
    }

    private static void SitesByCell()
    {
        var index = new CellIndex<string>();
        index.Put(5, "tile");
        index.Put(5, "wire"); // another layer of the same cell
        index.Put(5, "wire"); // told twice
        index.Put(6, "module");
        AssertEqual("tile,wire", string.Join(",", index.At(5)));
        AssertEqual("", string.Join(",", index.At(7)));

        foreach (string site in index.At(5))
            AssertTrue(index.Remove(site)); // removing while looking at the result
        AssertEqual(1, index.Cells);
        AssertTrue(!index.Remove("tile"));
        AssertEqual("module", string.Join(",", index.At(6)));

        index.Put(9, "module"); // another rocket module came below it
        AssertEqual("", string.Join(",", index.At(6)));
        AssertEqual("module", string.Join(",", index.At(9)));
        AssertEqual(1, index.Cells);
        index.Clear();
        AssertEqual(0, index.At(9).Length);
        AssertTrue(!index.Remove("module"));
    }

    private static void AssertTrue(bool cond, string? msg = null) { if (!cond) throw new Exception(msg ?? "Expected true"); }
    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Expected '{expected}', got '{actual}'");
    }
}
