using ONI_Together.DebugTools;
using ONI_Together.Misc;
using Shared.Commands;
using UnityEngine;

namespace ONI_Together.Patches.World.SideScreen
{
	/// <summary>
	/// Shows the selected object again after the network changed something about it, in place, the way the game does after its
	/// own changes (RootMenu.Refresh). Deselecting it and selecting it again closed and reopened the whole panel in one frame:
	/// scrolling, folding and the open tab were gone, a drag was cut off, and the panel no longer knew that the mouse was
	/// over it, so that the wheel zoomed the camera behind it until the pointer left and came back.
	/// </summary>
	internal static class SideScreenRefresh
	{
		private const float MinInterval = 0.1f; // the panels of storage lockers are slow to fill

		private static float _lastAt = -999f;
		private static GameObject _waiting;

		/// <param name="configHash">The setting that changed (BuildingConfigPacket.ConfigHash), 0 for anything else.</param>
		public static void Request(GameObject go, int configHash = 0)
		{
			if (go == null)
				return;
			try
			{
				bool typing = Utils.IsAnyTextInputFocused();
				// Incubators, planters and pedestals have a refresh of their own.
				if (!typing && ReceptacleSideScreenSync.TryRefreshOpenSideScreen(go))
					return;
				if (!IsShown(go))
					return;
				var action = Decide(go, configHash, typing);
				if (action == SideScreenRefreshAction.Skip)
					return;
				if (action == SideScreenRefreshAction.Later || Time.unscaledTime - _lastAt < MinInterval)
					_waiting = go; // Tick shows it: when the player is done, or after the last of a burst
				else
					Show(go, action);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[SideScreenRefresh] Refreshing the panels of {go.name} failed: {ex.Message}");
			}
		}

		/// <summary>Every frame.</summary>
		public static void Tick()
		{
			if (ReferenceEquals(_waiting, null) || Time.unscaledTime - _lastAt < MinInterval)
				return;
			var go = _waiting;
			try
			{
				if (go == null || !IsShown(go))
				{
					_waiting = null;
					return;
				}
				var action = Decide(go, 0, Utils.IsAnyTextInputFocused());
				if (action != SideScreenRefreshAction.Later)
					Show(go, action);
			}
			catch (System.Exception ex)
			{
				_waiting = null;
				DebugConsole.LogWarning($"[SideScreenRefresh] Refreshing the panels failed: {ex.Message}");
			}
		}

		private static bool IsShown(GameObject go) => RootMenu.Instance != null && RootMenu.Instance.selectedGO == go;

		private static SideScreenRefreshAction Decide(GameObject go, int configHash, bool typing) => SideScreenRefreshRules.Decide(
			configHash,
			hasTreeFilter: go.GetComponent<TreeFilterable>() != null,
			isGeoTuner: go.GetSMI<GeoTuner.Instance>() != null,
			textFocused: typing,
			dragging: Input.GetMouseButton(0));

		private static void Show(GameObject go, SideScreenRefreshAction action)
		{
			_waiting = null;
			_lastAt = Time.unscaledTime;
			if (action == SideScreenRefreshAction.Refresh || DetailsScreen.Instance == null || DetailsScreen.Instance.sideScreens == null)
			{
				RootMenu.Instance.Refresh();
				return;
			}
			// Giving these two their target again leaves another subscription behind every time; both can redraw without it.
			foreach (var side in DetailsScreen.Instance.sideScreens)
			{
				var screen = side.screenInstance;
				if (screen == null || !screen.gameObject.activeSelf)
					continue;
				if (screen is TreeFilterableSideScreen filter)
					filter.visualDirty = true;
				else if (screen is GeoTunerSideScreen geysers)
					geysers.RefreshOptions();
				else
					screen.SetTarget(go);
			}
			// The rest of RootMenu.Refresh: a new name, and buttons that say what a click does now.
			DetailsScreen.Instance.RefreshTitle();
			RootMenu.Instance.userMenu.Refresh(go);
		}
	}
}
