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
}
