#nullable enable
using System;
using System.Collections.Generic;
using HarmonyLib;
using ONI_Together.DebugTools;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// A pedestal or an incubator knows what stands on it by its id. What went to another planet since the checkpoint stays there
	/// (CrossedItems), so on the rolled-back planet that id means the thing over there: it was moved here on the spot, out of
	/// the storage it lies in. In the game itself both are always on one planet.
	/// </summary>
	[HarmonyPatch(typeof(SingleEntityReceptacle), "OnSpawn")]
	internal static class SingleEntityReceptacle_OnSpawn_Patch
	{
		private static void Prefix(SingleEntityReceptacle __instance)
		{
			var occRef = __instance.occupyObjectRef;
			var occupant = occRef?.Get();
			if (occRef == null || occupant == null)
				return;
			int here = __instance.GetMyWorldId();
			if (here < 0 || occupant.GetMyWorldId() == here) // below 0: on a rocket in flight
				return;
			DebugConsole.Log($"[WorldRollback] {__instance.name} on w{here} is empty now: {occupant.name} is on w{occupant.GetMyWorldId()} since.");
			occRef.Set(null);
		}
	}

	/// <summary>
	/// What other planets hold of the planet a live rollback replaces: automation receivers bound to its broadcasters, rockets
	/// that chose its launch pads, and the partner ends of its interplanetary pipes. For a few frames those buildings do
	/// not exist; a running planet asks for them every tick, and the game's Ref then forgets the id for good. So the bindings
	/// are noted before the teardown, by the cell of the building, and made again with the restored buildings (host and clients alike).
	/// </summary>
	internal sealed class LiveWorldSwapCrossRefs
	{
		private readonly List<KeyValuePair<LogicBroadcastReceiver, int>> _receivers = new List<KeyValuePair<LogicBroadcastReceiver, int>>();
		private readonly List<KeyValuePair<Ref<LaunchPad>, int>> _pads = new List<KeyValuePair<Ref<LaunchPad>, int>>();

		public static LiveWorldSwapCrossRefs Capture(WorldRect rect)
		{
			var refs = new LiveWorldSwapCrossRefs();
			try
			{
				var buildings = global::Components.BuildingCompletes.Items;
				for (int i = 0; i < buildings.Count; i++)
				{
					var building = buildings[i];
					if (building == null || Contains(rect, building) || !building.TryGetComponent<LogicBroadcastReceiver>(out var receiver))
						continue;
					var broadcaster = receiver.GetChannel();
					if (broadcaster != null && Contains(rect, broadcaster))
						refs._receivers.Add(new KeyValuePair<LogicBroadcastReceiver, int>(receiver, Grid.PosToCell(broadcaster)));
				}

				var crafts = global::Components.Clustercrafts.Items;
				for (int i = 0; i < crafts.Count; i++)
				{
					var craft = crafts[i];
					if (craft == null)
						continue;
					if (craft.TryGetComponent<RocketClusterDestinationSelector>(out var selector) && selector.m_launchPad != null)
						refs.AddPads(selector.m_launchPad.Values, rect);
					if (selector != null && selector.m_prevLaunchPad != null)
						refs.AddPads(new[] { selector.m_prevLaunchPad }, rect);
					if (craft.ModuleInterface != null && craft.ModuleInterface.preferredLaunchPad != null)
						refs.AddPads(craft.ModuleInterface.preferredLaunchPad.Values, rect);
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] Noting other planets' bindings to w{rect.WorldId} failed: {ex.Message}");
			}
			return refs;
		}

		private void AddPads(IEnumerable<Ref<LaunchPad>> slots, WorldRect rect)
		{
			foreach (var slot in slots)
			{
				var pad = slot?.Get();
				if (pad != null && Contains(rect, pad))
					_pads.Add(new KeyValuePair<Ref<LaunchPad>, int>(slot!, Grid.PosToCell(pad)));
			}
		}

		/// <summary>After the restored buildings have spawned.</summary>
		public void Restore(int worldId)
		{
			int bound = 0, gone = 0;
			foreach (var pair in _receivers)
			{
				try
				{
					if (pair.Key == null)
						continue;
					var broadcaster = BuildingAt<LogicBroadcaster>(pair.Value);
					if (broadcaster == null)
					{
						gone++; // built after the checkpoint: the receiver has no channel any more
						continue;
					}
					// Its subscriptions were made on the destroyed broadcaster; their numbers can be somebody else's on the new one.
					pair.Key.channelEventListeners.Clear();
					pair.Key.SetChannel(broadcaster);
					bound++;
				}
				catch (Exception ex)
				{
					DebugConsole.LogWarning($"[LiveWorldSwap] Binding a signal receiver to w{worldId} again failed: {ex.Message}");
				}
			}
			foreach (var pair in _pads)
			{
				var pad = BuildingAt<LaunchPad>(pair.Value);
				if (pad == null)
				{
					gone++;
					continue;
				}
				pair.Key.Set(pad);
				bound++;
			}
			if (bound + gone > 0)
				DebugConsole.Log($"[LiveWorldSwap] Other planets' bindings to w{worldId}: {bound} made again, {gone} without a building at the checkpoint.");
		}

		/// <summary>
		/// The restored end of an interplanetary pipe finds its partner on the other planet and gives it a second set of outlets;
		/// the first one belongs to the destroyed end. A sending end elsewhere still points at the destroyed receiving end.
		/// </summary>
		public static void RepairWarpConduits(WorldRect rect)
		{
			try
			{
				var receivers = new List<WarpConduitReceiver>();
				var senders = new List<WarpConduitSender>();
				var buildings = global::Components.BuildingCompletes.Items;
				for (int i = 0; i < buildings.Count; i++)
				{
					var building = buildings[i];
					if (building == null)
						continue;
					if (building.TryGetComponent<WarpConduitReceiver>(out var receiver))
						receivers.Add(receiver);
					else if (building.TryGetComponent<WarpConduitSender>(out var sender))
						senders.Add(sender);
				}

				int removed = 0;
				foreach (var receiver in receivers)
				{
					if (!Contains(rect, receiver))
						removed += RemoveStaleOutlets(receiver);
					if (receiver.solidPort.solidDispenser != null)
						receiver.solidPort.solidDispenser.solidOnly = true; // the game sets it only when the receiver itself spawns
				}
				foreach (var sender in senders)
				{
					if (sender.receiver != null)
						continue;
					foreach (var receiver in receivers)
					{
						if (receiver.GetMyWorldId() == sender.GetMyWorldId())
							continue;
						sender.receiver = receiver;
						WarpConduitStatus.UpdateWarpConduitsOperational(sender.gameObject, receiver.gameObject);
						break;
					}
				}
				if (removed > 0)
					DebugConsole.Log($"[LiveWorldSwap] Removed {removed} pipe outlet(s) that belonged to the replaced end on w{rect.WorldId}.");
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] Repairing the interplanetary pipes of w{rect.WorldId} failed: {ex.Message}");
			}
		}

		private static int RemoveStaleOutlets(WarpConduitReceiver receiver)
		{
			int removed = 0;
			foreach (var dispenser in receiver.GetComponents<ConduitDispenser>())
			{
				if (dispenser.storage != null || dispenser == receiver.gasPort.dispenser || dispenser == receiver.liquidPort.dispenser)
					continue;
				UnityEngine.Object.Destroy(dispenser);
				removed++;
			}
			foreach (var dispenser in receiver.GetComponents<SolidConduitDispenser>())
			{
				if (dispenser.storage != null || dispenser == receiver.solidPort.solidDispenser)
					continue;
				UnityEngine.Object.Destroy(dispenser);
				removed++;
			}
			if (removed == 0)
				return 0;

			// Every set of outlets also brought its own three airlock lights.
			var current = new HashSet<GameObject?> { receiver.gasPort.airlock?.gameObject, receiver.liquidPort.airlock?.gameObject, receiver.solidPort.airlock?.gameObject };
			var transform = receiver.transform;
			for (int i = transform.childCount - 1; i >= 0; i--)
			{
				var child = transform.GetChild(i).gameObject;
				if (child.name.Contains(".airlock_") && !current.Contains(child))
					Util.KDestroyGameObject(child);
			}
			return removed;
		}

		private static bool Contains(WorldRect rect, KMonoBehaviour thing)
		{
			var pos = thing.transform.position;
			return rect.ContainsPosition(pos.x, pos.y);
		}

		private static T? BuildingAt<T>(int cell) where T : KMonoBehaviour
		{
			if (!Grid.IsValidCell(cell))
				return null;
			var go = Grid.Objects[cell, (int)ObjectLayer.Building];
			return go != null ? go.GetComponent<T>() : null;
		}
	}
}
