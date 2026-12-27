#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Shared.Helpers;
using Shared.Perf;
using Shared.ServerMode;
using Shared.SharedUniverse;
using Shared.Sync;

/// <summary>Audit 2026-12-22, batch 4: servers that stay up, performance and settings.</summary>
internal static class AuditBatch4Tests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("AUD4 S5-02/S5-04: a settings file that is missing, empty, cut off or in use is told apart", SettingsFileStates),
        ("AUD4 S5-02/S5-04: a settings file that cannot be used is kept", SettingsFileIsKept),
        ("AUD4 S5-07: constants of the game are read from the running game", GameConstantsAreReadAtRuntime),
        ("AUD4 S5-12: other game builds are named once both are known", BuildNotice),
        ("AUD4 S2-10: the host can tell of every packet which planet it is about, or why it may pass", PacketsHaveAKnownPlanet),
        ("AUD4 S2-10: global plant RPCs are routed by plant and branch cell during a swap", PlantSwapScope),
        ("AUD S7-04: backup failure stops reload and disk join snapshots verify before replay", SaveFailureOrdering),
        ("AUD S2-11: a reused LAN slot cannot inherit a pending snapshot, upload or logic baseline", TransferLifetime),
        ("AUD4 S2-11: a join replay remembers lanes, and events queue behind it until it is through", ReplayLanes),
        ("AUD4 S4-02: a loose item's removal takes the lane of its spawn, a stored item's that of the storage", RemovalLanes),
        ("AUD4 S4-03: an object that was let go early takes nothing from the next one with its NetId", LateCleanupLeavesTheNextAlone),
        ("AUD4 S4-05: a machine that flips is left alone, its neighbours are not", FlippingMachine),
        ("AUD4 S4-05: a flipping machine still reconciles solid goods and genuine transfers", MixedStorage),
        ("AUD4 S4-06: no worn suit is taken off in the frame after a hang", NoSuitCheckAfterAHang),
        ("AUD4 S4-08: a client's own physics only gets time inside the steps of a rollback", NativeFrames),
        ("AUD4 S6-01: the server does not skip what cleans up", HeadlessKeepsCleaning),
        ("AUD4 S6-02: the same tile in the next frame is not made anew", TileVisualStays),
        ("AUD4 S6-07: a position alone cannot bind a global manager or map entity to a planet", StandingSomewhere),
        ("AUD4 S6-07: changing a rocket parent invalidates both logic and player defaults", RocketParentCaches),
        ("AUD4 S6-08: the health line shows private memory when it is known", PrivateMemoryInHealthLine),
        ("AUD4 S6-09: the pieces of a rollback keep to their share of the upload", UploadShare),
        ("AUD4 S6-09: failed swap sends retry in order without blocking another client", RetrySwapPiece),
        ("AUD4 S6-10: a burst is waited out, a line that never catches up is not", BacklogNeedsPatience),
        ("AUD4 S6-11: progress bar keys are equal by value", ProgressKeys),
    };

    private static void SettingsFileStates()
    {
        int reads = 0, waits = 0;
        SettingsFileState Read(Func<string> text, out Dictionary<string, int>? value, out string problem)
        {
            reads = waits = 0;
            return SettingsFile.Read<Dictionary<string, int>>(() => { reads++; return text(); },
                json => JsonSerializer.Deserialize<Dictionary<string, int>>(json), out value, out problem, () => waits++);
        }

        AssertEqual(SettingsFileState.Missing, Read(() => throw new FileNotFoundException(), out var value, out string problem));
        AssertTrue(value == null && reads == 1);
        AssertEqual(SettingsFileState.Missing, Read(() => throw new DirectoryNotFoundException(), out _, out _));

        AssertEqual(SettingsFileState.Loaded, Read(() => "{\"port\":7777}", out value, out problem));
        AssertTrue(value!["port"] == 7777 && problem.Length == 0 && reads == 1);

        AssertEqual(SettingsFileState.Damaged, Read(() => "", out value, out problem));
        AssertTrue(value == null && problem.Length > 0 && reads == SettingsFile.Attempts && waits == SettingsFile.Attempts - 1);
        AssertEqual(SettingsFileState.Damaged, Read(() => "{\"port\":77", out value, out problem));
        AssertTrue(value == null && problem.Length > 0);

        AssertEqual(SettingsFileState.Unreadable, Read(() => throw new IOException("in use"), out value, out problem));
        AssertEqual("in use", problem);
        AssertEqual(SettingsFileState.Unreadable, Read(() => throw new UnauthorizedAccessException(), out _, out _));

        // In use for a moment only, or read while another program was writing it.
        AssertEqual(SettingsFileState.Loaded, Read(() => reads < 3 ? throw new IOException("in use") : "{\"port\":1}", out value, out problem));
        AssertTrue(value!["port"] == 1 && problem.Length == 0);
        AssertEqual(SettingsFileState.Loaded, Read(() => reads == 1 ? "{\"po" : "{\"port\":2}", out value, out _));
        AssertEqual(2, value!["port"]);
    }

    private static void SettingsFileIsKept()
    {
        string dir = Path.Combine(Path.GetTempPath(), "oni-audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "config.json");
            var at = new System.DateTime(2026, 12, 23, 1, 45, 0);
            File.WriteAllText(path, "{ half");
            string kept = SettingsFile.SetAside(path, at);
            AssertEqual(path + ".bad-20261223-014500", kept);
            AssertTrue(!File.Exists(path) && File.ReadAllText(kept) == "{ half");
            File.WriteAllText(path, "{ again");
            AssertEqual(kept + "-2", SettingsFile.SetAside(path, at)); // never over an older one
            AssertEqual(string.Empty, SettingsFile.SetAside(path, at));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>The compiler copies a constant into the mod: after a game update it is still the old game's.</summary>
    private static void GameConstantsAreReadAtRuntime()
    {
        foreach (string project in new[] { "ONI_Together", "Shared" })
        {
            foreach (var (file, text) in Sources(project))
            {
                foreach (string line in text.Split('\n'))
                {
                    string code = line.Split("//")[0];
                    AssertTrue(!Regex.IsMatch(code, @"\bAction\.NumActions\b|\bKleiVersion\.ChangeList\b"), $"{file}: use GameBuild instead of {code.Trim()}");
                }
            }
        }
    }

    private static void BuildNotice()
    {
        AssertTrue(GameBuildNotice.Compare(764961, 764961) == null);
        AssertTrue(GameBuildNotice.Compare(0, 766861) == null && GameBuildNotice.Compare(764961, 0) == null);
        string notice = GameBuildNotice.Compare(764961, 766861)!;
        AssertTrue(notice.Contains("764961") && notice.Contains("766861"));
    }

    /// <summary>Read from the source: the packets need the game's types. A new packet that fails here belongs into SwapPacketScopeRules.</summary>
    private static void PacketsHaveAKnownPlanet()
    {
        var named = new HashSet<string>(SwapPacketScopeRules.NetIdFields.Concat(SwapPacketScopeRules.CellFields));
        var seen = new HashSet<string>();
        var unknown = new List<string>();
        foreach (var (file, text) in Sources("ONI_Together"))
        {
            foreach (Match m in Regex.Matches(text, @"\bclass\s+(\w+)\s*:\s*([^{\r\n]+)"))
            {
                if (!m.Groups[2].Value.Split(',').Any(b => Regex.IsMatch(b.Trim(), @"(^|\.)(IPacket|\w+Packet)$")))
                    continue;
                string name = m.Groups[1].Value;
                seen.Add(name);
                var fields = FieldsOf(text, m.Index + m.Length);
                bool placed = fields.Any(f => Regex.IsMatch(f.Name, "(Cell|NetI[dD])$") || f.Type.StartsWith("List<", StringComparison.Ordinal));
                if (placed && !fields.Any(f => f.Type == "int" && named.Contains(f.Name))
                    && !SwapPacketScopeRules.LookedInto.Contains(name) && !SwapPacketScopeRules.LetThrough.ContainsKey(name))
                    unknown.Add($"{name} ({Path.GetFileName(file)})");
            }
        }
        AssertTrue(seen.Count > 150, $"only {seen.Count} packets found");
        AssertEqual(string.Empty, string.Join(", ", unknown));
        foreach (string name in SwapPacketScopeRules.LookedInto.Concat(SwapPacketScopeRules.LetThrough.Keys))
            AssertTrue(seen.Contains(name), $"{name} is listed, but there is no such packet");
    }

    /// <summary>The fields of the class whose body starts after <paramref name="from"/>: what stands in it outside of any inner braces.</summary>
    private static List<(string Type, string Name)> FieldsOf(string text, int from)
    {
        var body = new StringBuilder();
        int depth = 0;
        for (int i = text.IndexOf('{', from); i >= 0 && i < text.Length; i++)
        {
            if (text[i] == '{')
                depth++;
            else if (text[i] == '}')
            {
                if (--depth == 0)
                    break;
            }
            else if (depth == 1)
                body.Append(text[i]);
        }
        const string field = @"^\s*(?:public|internal|private|protected)\s+(?:readonly\s+)?([\w.<>\[\]?]+(?:\s*,\s*[\w.<>\[\]?]+>)?)\s+(\w+(?:\s*,\s*\w+)*)\s*(?:;|=[^>])";
        var fields = new List<(string Type, string Name)>();
        foreach (Match m in Regex.Matches(body.ToString(), field, RegexOptions.Multiline))
        {
            foreach (string name in m.Groups[2].Value.Split(','))
                fields.Add((m.Groups[1].Value, name.Trim()));
        }
        return fields;
    }

    private static IEnumerable<(string File, string Text)> Sources(string project)
    {
        string root = Path.GetDirectoryName(FindRepoFile(Path.Combine(project, project + ".csproj")))!;
        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            string[] folders = Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar);
            if (folders[0] != "obj" && folders[0] != "bin")
                yield return (file, File.ReadAllText(file));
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

    private static void PlantSwapScope()
    {
        string plants = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Networking", "OxySync", "Components",
            "Plants", "PlantLifecycleSyncer.cs")));
        string swap = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "SharedUniverse", "LiveWorldSwapService.cs")));
        foreach (string op in new[] { "Spawn", "Remove" })
        {
            AssertTrue(plants.Contains($"Rpc{op}Plant(int plantNetId, int receptacleNetId, int cell,"));
            AssertTrue(plants.Contains($"Rpc{op}Branch(int branchNetId, int trunkNetId, int trunkCell, int branchCell,"));
            AssertTrue(plants.Contains($"Hash32(nameof(Rpc{op}Plant))") && plants.Contains($"Hash32(nameof(Rpc{op}Branch))"));
        }
        AssertTrue(plants.Contains("Deserialize(args, PlantHeader)[2]") && plants.Contains("Deserialize(args, BranchHeader)[3]"));
        int plant = swap.IndexOf("PlantLifecycleSyncer.TryGetPlantCell", StringComparison.Ordinal);
        AssertTrue(plant >= 0 && plant < swap.IndexOf("IsClientPendingSwapForNetId(clientId, rpc.NetId)", StringComparison.Ordinal));
        AssertTrue(swap.Contains("id.HasTag(GameTags.Plant)") && swap.Contains("!root.isSpawned"));
    }

    private static void SaveFailureOrdering()
    {
        string quick = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "ServerMode", "QuickCheckpointService.cs")));
        int reload = quick.IndexOf("private static IEnumerator ReloadHostCoroutine(", StringComparison.Ordinal);
        int validate = quick.IndexOf("VerifySaveFile(fullSrc", reload, StringComparison.Ordinal);
        int backup = quick.IndexOf("SaveCheckpoint(QuickCheckpointKind.PreReload, silent: true, prune: false) == null", reload, StringComparison.Ordinal);
        int replace = quick.IndexOf("VerifiedSave.MoveIntoPlace(", reload, StringComparison.Ordinal);
        AssertTrue(validate >= reload && backup > validate && replace > backup);
        AssertTrue(quick[backup..replace].Contains("throw new IOException("));
        AssertTrue(quick.IndexOf("PruneAfter(fullSrc)", reload, StringComparison.Ordinal) > replace);

        string helper = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Misc", "World", "SaveHelper.cs")));
        int disk = helper.IndexOf("public static byte[] CaptureIsolatedSaveBytes(", StringComparison.Ordinal);
        int check = helper.IndexOf("VerifySaveBytes(data", disk, StringComparison.Ordinal);
        AssertTrue(check > disk && check < helper.IndexOf("OnTransferSaveTaken(", disk, StringComparison.Ordinal));
        AssertTrue(check < helper.IndexOf("onSerialized?.Invoke()", disk, StringComparison.Ordinal));
        AssertTrue(helper.Contains("onSuccess(fileName, CaptureIsolatedSaveBytes("));
    }

    private static void TransferLifetime()
    {
        string root = Path.Combine("ONI_Together", "Networking");
        string session = File.ReadAllText(FindRepoFile(Path.Combine(root, "MultiplayerSession.cs")));
        foreach (string owner in new[] { "SaveFileRequestPacket", "LiveWorldSwapService", "ReliableBacklogGuard", "LogicTickBundleSync" })
            AssertTrue(session.Contains(owner + ".ForgetPlayer(id)"));
        string save = File.ReadAllText(FindRepoFile(Path.Combine(root, "Packets", "World", "SaveFileRequestPacket.cs")));
        AssertTrue(save.Contains("ReferenceEquals(MultiplayerSession.GetPlayer(requester), player)"));
        AssertTrue(save.Contains("_coalescedRequesters.Remove(id)") && save.Contains("_pendingStandardPauseRequesters.Remove(id)"));
        AssertTrue(save.Contains("string transferId = Guid.NewGuid()") && save.Contains("TransferId = transferId,"));
        AssertTrue(save.Contains("!SaveFileTransferManager.IsCurrent(steamID, transferId)"));
        var peers = new LogicTickPeerSet();
        peers.OnKeyframeSent(4);
        peers.Classify(4, ready: false);
        AssertTrue(peers.Classify(4, ready: true) == LogicTickTarget.Keyframe);
    }

    private static void ReplayLanes()
    {
        var buffer = new JoinReplayBuffer(1024, maxAgeSeconds: 60.0, createdAtSeconds: 0.0);
        AssertTrue(buffer.TryEnqueue(new byte[] { 1 }, 10, isPriority: false, 1.0, isEventLane: true));
        AssertTrue(buffer.TryEnqueue(new byte[] { 2 }, 11, isPriority: true, 1.0));
        foreach (var copy in new[] { buffer.TryClone(2.0)!, buffer })
        {
            AssertTrue(copy.TryDrainAll(3.0, out var entries));
            AssertEqual("1:True 2:False", string.Join(" ", entries.Select(e => $"{e.Payload[0]}:{e.IsEventLane}")));
        }

        var hold = new ReplayLaneHold();
        AssertTrue(hold.Holds(3000, 0.0));
        AssertTrue(hold.Holds(900, 4.0));
        AssertTrue(hold.Holds(3, 5.0));  // the last ones are on their way
        AssertTrue(hold.Holds(40, 5.9)); // the world went on: this came after the burst
        AssertTrue(!hold.Holds(40, 6.0));

        // Events come in pairs (a cell dug, a pile merged), and the first one still waits when the second asks.
        var busy = new ReplayLaneHold();
        int asked = 0;
        while (busy.Holds(asked % 2, asked / 2 * 0.05))
            AssertTrue(++asked < 100, "a busy world never gets its event lane back");
        AssertEqual(40, asked);
    }

    private static void RemovalLanes()
    {
        AssertTrue(RemovalBroadcastRules.OnEventLane(inStorage: false, secondsSinceStored: double.PositiveInfinity));
        AssertTrue(RemovalBroadcastRules.OnEventLane(inStorage: false, secondsSinceStored: 60.0));
        AssertTrue(!RemovalBroadcastRules.OnEventLane(inStorage: false, secondsSinceStored: 0.5)); // out of a conveyor chute: behind its store
        AssertTrue(!RemovalBroadcastRules.OnEventLane(inStorage: true, secondsSinceStored: 60.0));
        // The spawn's side of it: the removal arrives first only for a parked spawn, and then it is this object's.
        AssertEqual(PendingRemovalRules.SpawnOutcome.DiscardRemoved, PendingRemovalRules.Decide(replayingParkedSpawn: true, hasPendingRemoval: true, anotherSpawnParkedWithSameId: false));
        string spawn = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "Networking", "Packets", "World", "SpawnPrefabPacket.cs")));
        AssertTrue(Regex.IsMatch(spawn, @"class SpawnPrefabPacket\s*:[^{\r\n]*IEventLanePacket"));
    }

    private static void LateCleanupLeavesTheNextAlone()
    {
        var table = new IdentityShadowTable<object>();
        object gone = new object(), next = new object();
        table.Add(7, gone);
        AssertTrue(table.Remove(7, gone)); // let go at once, not when Unity destroys it at the end of the frame
        table.Add(7, next);
        AssertTrue(!table.Remove(7, gone)); // ... which comes now
        AssertTrue(ReferenceEquals(next, table.TakeLive(7, _ => true)));
    }

    private static void FlippingMachine()
    {
        const int pump = 7, fridge = 8, chunk = 3;
        var flipping = new FlippingHolders();
        AssertTrue(flipping.MayRequest(chunk, 100.0));
        flipping.Add(pump, chunk, 100.0);
        AssertTrue(flipping.Skips(pump, 101.0) && !flipping.Skips(fridge, 101.0));
        AssertTrue(!flipping.MayRequest(chunk, 129.0) && flipping.MayRequest(chunk, 130.0) && !flipping.MayRequest(chunk, 131.0));
        AssertTrue(flipping.MayRequest(chunk + 1, 101.0)); // another chunk is not slowed down
        flipping.Add(pump, chunk, 150.0); // it goes on flipping: the fridge's next turn does not move away
        AssertTrue(!flipping.MayRequest(chunk, 159.0) && flipping.MayRequest(chunk, 160.0));
        AssertEqual(1, flipping.ActiveChunks(200.0));
        AssertTrue(!flipping.Skips(pump, 270.0) && flipping.MayRequest(chunk, 270.0) && flipping.MayRequest(chunk, 271.0));
        AssertEqual(0, flipping.ActiveChunks(271.0));

        flipping.Add(pump, chunk, 300.0);
        flipping.Settled(chunk);
        AssertTrue(flipping.MayRequest(chunk, 301.0));
    }

    private static void MixedStorage()
    {
        var update = new StorageStep(StorageStepKind.Update, 1, 1);
        var drain = new StorageStep(StorageStepKind.Remove, -1, 0);
        var refill = new StorageStep(StorageStepKind.Spawn, 0, -1);
        var plan = new List<StorageStep> { drain, update, refill };
        FlippingHolders.DeferFluidChurn(plan, h => h == 0, l => l == 0);
        AssertEqual(1, plan.Count);
        AssertTrue(plan[0].Kind == StorageStepKind.Update);
        foreach (var other in new[] {
            new StorageStep(StorageStepKind.Spawn, 2, -1), new StorageStep(StorageStepKind.Remove, -1, 2),
            new StorageStep(StorageStepKind.MoveIn, 0, -1), new StorageStep(StorageStepKind.Adopt, 0, 1) })
        {
            plan = new List<StorageStep> { drain, other };
            FlippingHolders.DeferFluidChurn(plan, h => h == 0, l => l == 0);
            AssertEqual(2, plan.Count);
        }
    }

    private static void NoSuitCheckAfterAHang()
    {
        bool Runs(float frame) => SuitPhantomGuard.ShouldRunCheck(false, now: 120f, inGameSince: 0f, lastAnyHeardAt: 119.9f, lastSwapCompletedAt: -1f,
            phantomSeconds: 45f, hostSilencePauseSeconds: 15f, lastFrameSeconds: frame);
        AssertTrue(Runs(0.03f) && Runs(1f));
        AssertTrue(!Runs(60f)); // the host's reports of that minute are still in the queue
    }

    private static void NativeFrames()
    {
        AssertTrue(NativeFrameRules.Freeze(active: true, inSwapWork: false, elapsedSeconds: 0.2f)); // also between the steps of a rollback
        AssertTrue(!NativeFrameRules.Freeze(active: true, inSwapWork: true, elapsedSeconds: 0.2f));
        AssertTrue(!NativeFrameRules.Freeze(active: true, inSwapWork: false, elapsedSeconds: 0f));
        AssertTrue(!NativeFrameRules.Freeze(active: false, inSwapWork: false, elapsedSeconds: 0.2f));
    }

    private static void HeadlessKeepsCleaning()
    {
        string source = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "ServerMode", "DedicatedHeadlessPatches.cs")));
        AssertTrue(!source.Contains("TryPatchSkipVoid(harmony, \"NameDisplayScreen\""), "its LateUpdate also lets go of the name plates of the dead");
        AssertTrue(source.Contains("RemoveDestroyedEntries"));
    }

    private static void TileVisualStays()
    {
        AssertTrue(CursorVisualRules.Keep("Tile", "Tile", hasBuilding: false, hasTile: true));
        AssertTrue(CursorVisualRules.Keep("Ladder", "Ladder", hasBuilding: true, hasTile: false));
        AssertTrue(!CursorVisualRules.Keep("Tile", "Tile", hasBuilding: false, hasTile: false));
        AssertTrue(!CursorVisualRules.Keep("Tile", "MeshTile", hasBuilding: false, hasTile: true));
        AssertTrue(!CursorVisualRules.Keep("", "", hasBuilding: true, hasTile: true) && !CursorVisualRules.Keep("Tile", null, true, true));
    }

    private static void StandingSomewhere()
    {
        AssertTrue(!WorldTimelineModel.StandsSomewhere(0f, 0f));
        AssertTrue(WorldTimelineModel.StandsSomewhere(120.5f, 3f) && WorldTimelineModel.StandsSomewhere(0f, 12f) && WorldTimelineModel.StandsSomewhere(-1f, -1f));
        AssertTrue(WorldTimelineModel.StandsSomewhere(119.5f, 205f)); // SaveGame in w0
        AssertTrue(WorldTimelineModel.StandsSomewhere(-1f, 0f)); // star map

        // The Unity entry point is not linked into Core.Tests. Guard the actual order, not a copy of the resolver.
        string source = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "SharedUniverse", "WorldTimelineService.cs")));
        int start = source.IndexOf("public static int TryResolveGameObjectWorldId(", StringComparison.Ordinal);
        int end = source.IndexOf("public static bool IsComponentPaused(", start, StringComparison.Ordinal);
        string resolver = source[start..end];
        AssertTrue(source[..start].Contains("ReferenceEquals(go, SaveGame.Instance.gameObject)"));
        int global = resolver.IndexOf("IsGlobalManagerObject(go)", StringComparison.Ordinal);
        int physical = resolver.IndexOf("PhysicalWorldId(go)", StringComparison.Ordinal);
        int storedMinion = resolver.IndexOf("TryGetComponent<StoredMinionIdentity>", StringComparison.Ordinal);
        int posToCell = resolver.IndexOf("Grid.PosToCell", StringComparison.Ordinal);
        AssertTrue(global >= 0 && physical > global && global < resolver.IndexOf("go.GetMyWorldId()", StringComparison.Ordinal));
        AssertTrue(storedMinion > global && (posToCell < 0 || posToCell > storedMinion));
        AssertTrue(!resolver.Contains("StandsSomewhere"));
        AssertTrue(resolver.Contains("RectTransform") && resolver.Contains("eq.isEquipped"));
        AssertTrue(resolver.IndexOf("TryGetComponent<WorldContainer>", StringComparison.Ordinal) <
            resolver.IndexOf("TryGetComponent<ClusterGridEntity>", StringComparison.Ordinal));
    }

    private static void RocketParentCaches()
    {
        string source = File.ReadAllText(FindRepoFile(Path.Combine("ONI_Together", "SharedUniverse", "WorldTimelineSimPatches.cs")));
        int start = source.IndexOf("nameof(WorldContainer.SetParentIdx)", StringComparison.Ordinal);
        int end = source.IndexOf("[HarmonyPatch(", start, StringComparison.Ordinal);
        AssertTrue(source[start..end].Contains("LogicCircuitManager_Refresh_Patch.ClearBuffer()"));
        AssertTrue(source[start..end].Contains("PlayerDefaultsState.Instance?.InvalidateWorldCache()"));
        AssertTrue(source.Contains("nameof(PressureVulnerable.SlicedSim1000ms)"));
    }

    private static void PrivateMemoryInHealthLine()
    {
        AssertTrue(!DedicatedHealthFormatter.Format(new DedicatedHealthSnapshot()).Contains("privMB"));
        AssertTrue(DedicatedHealthFormatter.Format(new DedicatedHealthSnapshot { PrivateMB = 5900 }).Contains("gcHeapMB=0 privMB=5900 players="));
    }

    private static void UploadShare()
    {
        const int cap = 500 * 1024, piece = 32 * 1024, pieces = 60;
        var paced = new[] { true, false, true, true }; // the second one is in the host's own network
        var sent = new List<(double At, int Client, int Piece)>();
        var upload = new SwapUploadSchedule(pieces, paced, cap, now: 0.0);
        for (int frame = 0; !upload.Done; frame++)
        {
            double now = frame / 60.0;
            AssertTrue(now < 60.0, "it never ends");
            upload.Frame(now, (client, index) => { sent.Add((now, client, index)); return piece; });
        }
        for (int c = 0; c < paced.Length; c++)
            AssertTrue(sent.Where(s => s.Client == c).Select(s => s.Piece).SequenceEqual(Enumerable.Range(0, pieces)));
        AssertTrue(sent.Where(s => s.Client == 1).Max(s => s.At) < 0.3);

        var remote = sent.Where(s => paced[s.Client]).ToList();
        foreach (var first in remote)
            AssertTrue(remote.Count(s => s.At >= first.At && s.At < first.At + 1.0) * piece <= cap);
        double seconds = remote.Max(s => s.At); // three times 1.9 MB at 300 KB/s
        AssertTrue(seconds > 15.0 && seconds < 25.0, $"{seconds:F1}s");

        var lonely = new SwapUploadSchedule(pieces, new[] { false, false }, cap, now: 0.0);
        while (!lonely.Done)
            lonely.Frame(0.0, (client, index) => client == 0 ? -1 : index); // client 0 is gone, the other one still gets all
        AssertEqual(SwapUploadSchedule.MinBytesPerSecond, SwapUploadSchedule.RateFor(0));
    }

    private static void RetrySwapPiece()
    {
        var schedule = new SwapUploadSchedule(3, new[] { false, false }, 500 * 1024, 0);
        var first = new List<int>();
        var other = new List<int>();
        int Send(int client, int index)
        {
            (client == 0 ? first : other).Add(index);
            return client == 0 && first.Count == 2 ? SwapUploadSchedule.RetryNextFrame : 32 * 1024;
        }
        schedule.Frame(0, Send);
        AssertTrue(!schedule.Done);
        AssertEqual("0,1", string.Join(",", first));
        AssertEqual("0,1,2", string.Join(",", other));
        schedule.Frame(0.1, Send);
        AssertTrue(schedule.Done);
        AssertEqual("0,1,1,2", string.Join(",", first));
        AssertEqual(3, other.Count);
    }

    private static void BacklogNeedsPatience()
    {
        var burst = new ReliableBacklogWatch(); // a join's replay: long, but shorter every second
        for (int t = 0; t < 40; t++)
            AssertTrue(!burst.Observe(Math.Max(0, 8000 - 200 * t), 0.0, 1000.0 + t));

        AssertEqual(20, FirstAlarm(t => 300 + 50 * t, _ => 0.0));
        AssertEqual(10, FirstAlarm(_ => 2500, _ => 0.0));
        AssertEqual(-1, FirstAlarm(_ => 250, _ => 0.0));
        AssertEqual(-1, FirstAlarm(t => 2500 + t, _ => 30.0)); // the line is down: that is for the timeout, or it recovers
        AssertEqual(15, FirstAlarm(_ => 2500, t => t >= 3 && t < 8 ? 5.0 : 0.0)); // five seconds without a sign do not count

        var away = new ReliableBacklogWatch(); // gone to load the world, and back with the same id
        for (int t = 0; t < 8; t++)
            AssertTrue(!away.Observe(2500, 0.0, 1000.0 + t));
        AssertTrue(!away.Observe(2500, 0.0, 1060.0));
        AssertTrue(!away.Observe(2500, 0.0, 1061.0));
    }

    /// <summary>The second in which the watch gives up, within two minutes; -1 when it does not.</summary>
    private static int FirstAlarm(Func<int, int> waiting, Func<int, double> silent)
    {
        var watch = new ReliableBacklogWatch();
        for (int t = 0; t < 120; t++)
        {
            if (watch.Observe(waiting(t), silent(t), 500.0 + t))
                return t;
        }
        return -1;
    }

    private static void ProgressKeys()
    {
        var a = new RemoteProgressKey(42, 1);
        AssertTrue(a.Equals(new RemoteProgressKey(42, 1)) && a.Equals((object)new RemoteProgressKey(42, 1)));
        AssertEqual(a.GetHashCode(), new RemoteProgressKey(42, 1).GetHashCode());
        AssertTrue(!a.Equals(new RemoteProgressKey(42, 0)) && !a.Equals(new RemoteProgressKey(43, 1)) && !a.Equals("42"));
        var bars = new Dictionary<RemoteProgressKey, int> { [a] = 5 };
        AssertTrue(bars.TryGetValue(new RemoteProgressKey(42, 1), out int bar) && bar == 5);
    }

    private static void AssertTrue(bool cond, string? msg = null) { if (!cond) throw new Exception(msg ?? "Expected true"); }
    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Expected '{expected}', got '{actual}'");
    }
}
