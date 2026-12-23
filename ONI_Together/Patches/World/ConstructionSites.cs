using HarmonyLib;
using Shared.Commands;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// All construction sites by cell. The grid knows one object per layer and cell only, and not every site is it (a plant can
	/// hold the layer); without this the whole scene was searched for every building that was finished.
	/// </summary>
	internal static class ConstructionSites
	{
		private static readonly CellIndex<Constructable> Index = new CellIndex<Constructable>();

		public static Constructable[] At(int cell) => Index.At(cell);

		public static void ResetOnLevelLoad() => Index.Clear();

		[HarmonyPatch(typeof(Constructable), "OnPrefabInit")]
		internal static class Constructable_OnPrefabInit_Patch
		{
			private static void Postfix(Constructable __instance) => Index.Put(Grid.PosToCell(__instance), __instance);
		}

		/// <summary>The only sites that move: rocket modules, when one is added, removed or swapped below them.</summary>
		[HarmonyPatch(typeof(ReorderableBuilding), "MarkBuilding")]
		internal static class ReorderableBuilding_MarkBuilding_Patch
		{
			private static void Postfix(GameObject go)
			{
				if (go != null && go.TryGetComponent<Constructable>(out var site))
					Index.Put(Grid.PosToCell(site), site);
			}
		}

		[HarmonyPatch(typeof(Constructable), "OnCleanUp")]
		internal static class Constructable_OnCleanUp_Patch
		{
			private static void Prefix(Constructable __instance) => Index.Remove(__instance);
		}
	}
}
