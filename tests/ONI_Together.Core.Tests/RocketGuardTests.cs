using Shared.Rockets;
using Shared.ServerMode;
using Shared.SharedUniverse;
using System.Collections.Generic;
using System;
using System.IO;


internal static class RocketGuardTests
{
	public static readonly (string Name, System.Action Run)[] All =
	{
		(nameof(OnlyPadMayUseCellAfterIdentityMiss), OnlyPadMayUseCellAfterIdentityMiss),
		(nameof(OffGridPortAndLatePairing), OffGridPortAndLatePairing),
		(nameof(ColonySavePaths), ColonySavePaths),
		(nameof(RocketRollback), RocketRollback),
		(nameof(RosterAndIdentity), RosterAndIdentity),
		(nameof(RollbackConflicts), RollbackConflicts),
	};

	private static void Check(bool ok)
	{
		if (!ok) throw new System.Exception("Rocket guard mismatch");
	}

	private static void OnlyPadMayUseCellAfterIdentityMiss()
	{
		foreach (var kind in System.Enum.GetValues<RocketOpKind>())
		{
			Check((kind == RocketOpKind.AddBase) == RocketTargetRules.MayUseCell(kind, 42));
			Check(RocketTargetRules.MayUseCell(kind, 0));
		}
	}

	private static void RosterAndIdentity()
	{
		Check(RocketNetId.NeedsFreshId(true, true, true));
		Check(!RocketNetId.NeedsFreshId(false, true, true));
		Check(!RocketNetId.NeedsFreshId(true, false, true));
		Check(!RocketNetId.NeedsFreshId(true, true, false));
		Check(CraftRoster.ExtraToDelete(1, CraftStatusCode.InFlight, true, false, 0));
		Check(!CraftRoster.ExtraToDelete(1, CraftStatusCode.InFlight, false, false, 0));
		Check(!CraftRoster.ExtraToDelete(1, CraftStatusCode.InFlight, true, true, 1));
		Check(!CraftRoster.ExtraToDelete(1, CraftStatusCode.Grounded, true, false, 0));
		Check(!CraftRoster.ExtraToDelete(1, CraftStatusCode.InFlight, true, false, CraftState.MaxCrafts));
		Check(HazardProgress.Clamp(300f) == 300f && HazardProgress.Clamp(9999f) == 600f && HazardProgress.Clamp(-1f) == 0f);
	}

	private static void RollbackConflicts()
	{
		var person = Protocol28WorldTimelineTests.MakeEntity("Minion", 1f, 1f, 7);
		var identity = new SaveComponentBlob { TypeName = "MinionIdentity",
			RawBytes = new byte[] { 4, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 65, 100, 97 } };
		person.Components.Add(identity);
		Check(RocketSaveRules.MinionName(person) == "Ada");
		identity.TypeName = "StoredMinionIdentity";
		identity.RawBytes = new byte[] { 3, 0, 0, 0, 65, 100, 97 };
		Check(RocketSaveRules.MinionName(person) == "Ada");
		var records = new KsavSection { Groups = { new KsavPrefabGroup { Records = { person } } } };
		var crew = RocketSaveRules.Crew(records);
		Check(crew.SetEquals(new[] { 7 }));
		var map = new RocketSave();
		RocketSaveRules.VerifyClosure(map, records, crew);
		records.Groups[0].Records.Add(person);
		try { RocketSaveRules.VerifyClosure(map, records, crew); }
		catch (InvalidDataException) { return; }
		throw new Exception("Duplicate crew instance accepted");
	}

	private static void RocketRollback()
	{
		var cabin = new WorldRect(16, 20, 0, 8, 8);
		var cells = new List<int> { 1, 22, 33 };
		RocketSaveRules.SpliceOverworldCells(cells, new List<int> { 23, 35 }, new[] { cabin }, new[] { cabin }, x => (x, 3));
		Check(string.Join(",", cells) == "1,33,23");
		RocketSaveRules.SpliceOverworldCells(cells, new List<int>(), new[] { cabin }, Array.Empty<WorldRect>(), x => (x, 3));
		Check(string.Join(",", cells) == "1,33");
		var manager = new byte[] { 14, 0, 0, 0, 16, 0, 0, 0 };
		Check(ReferenceEquals(manager, RocketSaveRules.ActiveWorld(manager, 4, new[] { 4, 16 }, 4)));
		var changed = RocketSaveRules.ActiveWorld(manager, 4, new[] { 4 }, 4);
		Check(changed[0] == 14 && changed[4] == 4 && manager[4] == 16);
		var model = new WorldTimelineModel();
		model.GetOrCreate(16).PendingTimeShiftSeconds = -1884.5;
		model.Restore(model.Capture());
		Check(model.GetOrCreate(16).PendingTimeShiftSeconds == -1884.5);
		var clock = new byte[16];
		BitConverter.GetBytes(3.75f).CopyTo(clock, 8);
		BitConverter.GetBytes(2).CopyTo(clock, 12);
		var doc = new SaveFileDocument();
		var record = new SaveLoadRootRecord();
		record.Components.Add(new SaveComponentBlob { TypeName = "GameClock", RawBytes = clock });
		doc.Ksav.Groups.Add(new KsavPrefabGroup { Records = { record } });
		Check(RocketSaveRules.Clock(doc) == 1203.75);
		var map = new RocketSave();
		RocketSaveRules.VerifyClosure(map, doc.Ksav, new HashSet<int>());
		map.Crafts[1] = new SavedRocket { Modules = { 2 } };
		try { RocketSaveRules.VerifyClosure(map, doc.Ksav, new HashSet<int>()); }
		catch (InvalidDataException) { return; }
		throw new Exception("Missing module accepted");
	}

	private static void ColonySavePaths()
	{
		const string cp = QuickCheckpointRules.SubFolderName;
		var roots = new[] { "save_files" };
		ColonySaveLocation Resolve(string path, string name) => ColonySavePathRules.Resolve(path, name, "至冬", roots);
		string main = Path.Combine("至冬", "至冬.sav");
		foreach (string bad in new[] { "", "cp_manual_x.sav", "~temp.sav" })
		{
			var nested = Resolve($"至冬/{cp}/{cp}/cp_auto_x.sav", bad);
			Check(nested.FromSubFolder && nested.MainSavePath == main && nested.CheckpointDir == Path.Combine("至冬", cp));
		}
		Check(Resolve($"至冬/{cp}/cp_presl_x.sav", "original Cycle 77.sav").MainSavePath == Path.Combine("至冬", "original.sav"));
		Check(Resolve("save_files/auto_save/x.sav", "至冬.sav").MainSavePath == Path.Combine("save_files", main));
		Check(Resolve("至冬/auto_save/x.sav", "至冬.sav").MainSavePath == main);
		Check(Resolve($"至冬/auto_save/{cp}/cp_manual_x.sav", "cp_auto_bad.sav").MainSavePath == main);
		Check(ColonySavePathRules.IsInCheckpointDir($"至冬/{cp}/nested/anything.sav"));
		var backup = Resolve("backups/one/x.sav", "other.sav");
		Check(backup.IsBackup && backup.MainSavePath == Path.Combine("backups", "one", "x.sav"));
		Check(Resolve("D/x.sav", "other.sav").MainSavePath == Path.Combine("D", "x.sav"));
	}

	private static void OffGridPortAndLatePairing()
	{
		Check(!ConduitPartnerRules.MayFindOffGrid(false, true));
		Check(!ConduitPartnerRules.MayFindOffGrid(true, false));
		Check(ConduitPartnerRules.MayFindOffGrid(true, true));
		Check(!InteriorPairRules.MayPairNow(true, 16, false));
		Check(InteriorPairRules.MayPairNow(true, 16, true));
		Check(InteriorPairRules.MayPairNow(false, 16, false));
		Check(InteriorPairRules.MayPairNow(true, -1, false));
	}
}
