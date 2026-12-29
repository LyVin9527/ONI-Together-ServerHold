namespace Shared.Rockets
{
	public static class RocketNetId
	{
		public static bool NeedsFreshId(bool host, bool module, bool otherLiveHolder) => host && module && otherLiveHolder;
	}

	public static class CraftRoster
	{
		public static bool ExtraToDelete(int id, byte status, bool previouslyKnown, bool stillPresent, int rosterCount) =>
			id != 0 && status == CraftStatusCode.InFlight && previouslyKnown && !stillPresent && rosterCount < CraftState.MaxCrafts;

		/// <summary>
		/// A-06: On a full host roster (including the client's very first join roster after hot-join self-destruct!),
		/// any local craft with a valid non-zero NetId absent from the host's roster is departed and must be retired
		/// once settled (or deferred briefly while Launching/Landing/!stackReady).
		/// </summary>
		public static bool IsDepartedOnFullRoster(int id, bool previouslyKnownOrInitialJoinRoster, bool stillPresent, int rosterCount) =>
			id != 0 && previouslyKnownOrInitialJoinRoster && !stillPresent && rosterCount < CraftState.MaxCrafts;

		public static bool ShouldRetireNow(int id, byte status, bool previouslyKnownOrInitialJoinRoster, bool stillPresent, int rosterCount, bool stackReady, bool graceExpired) =>
			IsDepartedOnFullRoster(id, previouslyKnownOrInitialJoinRoster, stillPresent, rosterCount)
			&& stackReady
			&& (status == CraftStatusCode.InFlight || status == CraftStatusCode.Grounded || graceExpired);

		public static bool ShouldDeferRetire(int id, byte status, bool previouslyKnownOrInitialJoinRoster, bool stillPresent, int rosterCount, bool stackReady) =>
			IsDepartedOnFullRoster(id, previouslyKnownOrInitialJoinRoster, stillPresent, rosterCount)
			&& (!stackReady || (status != CraftStatusCode.InFlight && status != CraftStatusCode.Grounded));
	}

	public static class HazardProgress
	{
		public static float Clamp(float value) => float.IsNaN(value) ? 0f : System.Math.Max(0f, System.Math.Min(600f, value));
	}

	public static class RocketTargetRules
	{
		// A moved stack can put a different module in the same cell within a single frame.
		public static bool MayUseCell(RocketOpKind kind, int netId) => netId == 0 || kind == RocketOpKind.AddBase;
	}

	public static class ConduitPartnerRules
	{
		public static bool MayFindOffGrid(bool hasDoor, bool hasTarget) => hasDoor && hasTarget;
	}

	public static class InteriorPairRules
	{
		public static bool MayPairNow(bool client, int target, bool doorExists) => !client || target < 0 || doorExists;
	}

	public static class LaunchPadGuardRules
	{
		/// <summary>
		/// U60-764961 LaunchPad.AddBaseModule instantiates an empty Clustercraft and throws NRE when TryPlace returns null.
		/// Guard every non-instant call with HasRocket + bottom building cell + IsValidPlaceLocation before entering AddBaseModule.
		/// </summary>
		public static bool CanAddBaseModule(
			bool padValid,
			bool defValid,
			bool bottomCellValid,
			bool padHasRocket,
			bool bottomCellOccupied,
			bool instantBuild,
			bool validPlaceLocation) =>
			padValid && defValid && bottomCellValid && !padHasRocket && !bottomCellOccupied
			&& (instantBuild || validPlaceLocation);
	}

	public static class AxialWireRules
	{
		/// <summary>Wire string stays "Q,R" (P40 wire-compatible).</summary>
		public static string FormatQR(int q, int r) => $"{q},{r}";

		/// <summary>Parses wire string "Q,R" into explicit (r, q) for U60's AxialI(int r, int q) constructor.</summary>
		public static bool TryParseQR(string? value, out int r, out int q)
		{
			r = 0;
			q = 0;
			if (string.IsNullOrEmpty(value))
				return false;
			int comma = value!.IndexOf(',');
			if (comma <= 0 || comma >= value.Length - 1)
				return false;
			return int.TryParse(value.Substring(0, comma), out q)
				&& int.TryParse(value.Substring(comma + 1), out r);
		}

		/// <summary>
		/// Non-assignable ballistic/hazard selectors (EscapePod, RailGunPayload, MeteorShower, etc.) must never echo
		/// destinations back to the host. EntityClusterDestinationSelector (MissileLauncher) toggles assignable dynamically
		/// with ammo permissions, so clearing its destination (AxialI.INVALID) remains allowed even if assignable just flipped false.
		/// </summary>
		public static bool ShouldSyncDestination(bool assignable, bool isClearInvalid, bool isEntitySelector) =>
			assignable || (isClearInvalid && isEntitySelector);

		public static bool ShouldAcceptDestination(bool assignable, bool isClearInvalid, bool isEntitySelector) =>
			assignable || (isClearInvalid && isEntitySelector);
	}

	public static class RocketSaveQuiescenceRules
	{
		/// <summary>
		/// A rocket in CraftStatus.Landing while any module is still off-grid (-1,-1) — or in CraftStatus.Launching
		/// before DoLaunch/Fuel/Path complete — must NEVER be frozen into a barrier checkpoint, because reloading a
		/// Landing+off-grid rocket crashes LaunchableRocketCluster.InitialFlightAnimOffsetForLanding with IndexOutOfRange.
		/// </summary>
		public static bool IsQuiescentForSave(byte craftStatus, bool anyModuleOffGrid)
		{
			if (craftStatus == CraftStatusCode.Landing && anyModuleOffGrid)
				return false;
			if (craftStatus == CraftStatusCode.Launching)
				return false;
			return true;
		}
	}
}
