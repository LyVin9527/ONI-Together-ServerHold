using System.Collections.Generic;
using KSerialization;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// The last printing-pod shipments that arrived (<see cref="PodMailLedger"/>), saved with the colony on the SaveGame object.
	/// Only the host writes and reads it: a single-planet rollback asks which goods crossed planets after its checkpoint. A
	/// component of its own, not a field of <see cref="PodMailState"/>: a rollback refuses to mix saves whose data of the
	/// same type has different fields, so every checkpoint from before this version would become unusable.
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public class PodMailLedgerState : KMonoBehaviour
	{
		public static PodMailLedgerState Instance { get; private set; }

		[Serialize] internal List<int> ids = new List<int>();
		[Serialize] internal List<int> fromWorlds = new List<int>();
		[Serialize] internal List<int> toWorlds = new List<int>();
		[Serialize] internal List<float> deliveredAt = new List<float>();
		[Serialize] internal List<int> itemCounts = new List<int>();
		[Serialize] internal List<float> masses = new List<float>();

		public PodMailLedger Ledger { get; } = new PodMailLedger();

		public override void OnPrefabInit()
		{
			base.OnPrefabInit();
			Instance = this;
		}

		public override void OnCleanUp()
		{
			if (Instance == this)
				Instance = null;
			base.OnCleanUp();
		}

		public override void OnForcedCleanUp()
		{
			if (Instance == this)
				Instance = null;
			base.OnForcedCleanUp();
		}

		[System.Runtime.Serialization.OnDeserialized]
		private void OnDeserialized()
		{
			if (!SingleWorldRollbackService.IsSplicingSave)
				Ledger.Restore(ids, fromWorlds, toWorlds, deliveredAt, itemCounts, masses);
		}

		[System.Runtime.Serialization.OnSerializing]
		private void OnSerializing()
		{
			if (SingleWorldRollbackService.IsSplicingSave)
				return;
			ids = new List<int>();
			fromWorlds = new List<int>();
			toWorlds = new List<int>();
			deliveredAt = new List<float>();
			itemCounts = new List<int>();
			masses = new List<float>();
			foreach (var d in Ledger.Entries)
			{
				ids.Add(d.Id);
				fromWorlds.Add(d.FromWorld);
				toWorlds.Add(d.ToWorld);
				deliveredAt.Add(d.DeliveredAt);
				itemCounts.Add(d.ItemCount);
				masses.Add(d.Mass);
			}
		}

		/// <summary>HOST: a shipment's items were dropped at <paramref name="arrivedAt"/>.</summary>
		public static void Record(MailShipment shipment, int arrivedAt, int itemCount, float mass)
		{
			if (Instance == null || shipment == null || itemCount <= 0 || arrivedAt == shipment.FromWorld)
				return;
			Instance.Ledger.Add(new MailDelivery
			{
				Id = shipment.Id,
				FromWorld = shipment.FromWorld,
				ToWorld = arrivedAt,
				DeliveredAt = GameClock.Instance != null ? GameClock.Instance.GetTime() : shipment.ArriveAt,
				ItemCount = itemCount,
				Mass = mass,
			});
		}
	}
}
