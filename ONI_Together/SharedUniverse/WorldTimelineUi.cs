using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.ServerMode;
using Shared.SharedUniverse;
using UnityEngine;
using UnityEngine.UI;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Lightweight IMGUI/HUD status bar + WorldSelector row indicators for per-planet pause &amp; independent timeline.
	/// Displays the viewed planet's independent cycle vs global cycle ("本星 C50 | 全局 C100 [已暂停]"),
	/// one-click per-planet pause/resume, "Pause All My Worlds", secondary asteroid claim/release,
	/// and self-service single-planet rollback (Ctrl+F9).
	/// </summary>
	internal sealed class WorldTimelineUi : MonoBehaviour
	{
		private static WorldTimelineUi _instance;
		private static bool _dirty;
		private static int _cacheVersion;

		private GUIStyle _boxStyle;
		private GUIStyle _labelStyle;
		private GUIStyle _pausedLabelStyle;
		private GUIStyle _btnStyle;
		private Texture2D _bgTex;

		// Cached per-OnGUI display state so OnGUI never allocates lists/strings on every Unity IMGUI event.
		private int _cachedVersion = -1;
		private int _cachedWorld = -1;
		private int _cachedLocalCycle = -1;
		private int _cachedLocalPct = -1;
		private int _cachedGlobalCycle = -1;
		private int _cachedGlobalPct = -1;
		private WorldPauseReason _cachedReason = (WorldPauseReason)255;
		private bool _cachedPaused;
		private string _cachedTitle = string.Empty;
		private List<int> _cachedMyWorlds = new List<int>();
		private bool _cachedAnyMineRunning;

		private BarShield _shield;
		private int _barDrawnFrame = -1;

		/// <summary>
		/// The game knows nothing of IMGUI: a click on a button of the bar also went to the tool behind it (a deconstruct order on the
		/// cell under "pause"), and the wheel zoomed the camera. An invisible panel of the bar's size takes both.
		/// </summary>
		private sealed class BarShield : KScreen
		{
			public RectTransform Area;

			public static BarShield Create()
			{
				// Not kept over a scene change: the game's screen stack is not either.
				var root = new GameObject("OniTogetherTimelineBarShield");
				var canvas = root.AddComponent<Canvas>();
				canvas.renderMode = RenderMode.ScreenSpaceOverlay; // without a scaler one unit is one pixel, as in IMGUI
				canvas.sortingOrder = 32767; // IMGUI is over everything (the game's UnityMouseCatcherUI does the same)
				root.AddComponent<GraphicRaycaster>();

				var panel = new GameObject("Area", typeof(RectTransform));
				panel.transform.SetParent(root.transform, false);
				var area = (RectTransform)panel.transform;
				area.anchorMin = area.anchorMax = area.pivot = new Vector2(0f, 1f);
				var image = panel.AddComponent<Image>();
				image.color = Color.clear;
				image.raycastTarget = true;

				var shield = panel.AddComponent<BarShield>();
				shield.Area = area;
				shield.ConsumeMouseScroll = true;
				shield.activateOnSpawn = true;
				return shield;
			}

			/// <summary>IMGUI coordinates: y goes down from the top edge.</summary>
			public void Cover(Rect rect)
			{
				Area.anchoredPosition = new Vector2(rect.x, -rect.y);
				Area.sizeDelta = rect.size;
			}
		}

		private void CoverBar(Rect rect)
		{
			_barDrawnFrame = Time.frameCount;
			if (_shield == null)
				_shield = BarShield.Create();
			else if (!_shield.gameObject.activeSelf)
				_shield.Show(true);
			_shield.Cover(rect);
		}

		private void UncoverHiddenBar()
		{
			if (_shield != null && _shield.gameObject.activeSelf && Time.frameCount - _barDrawnFrame > 1)
				_shield.Show(false);
		}

		public static bool IsAlive => _instance != null;

		public static void Ensure()
		{
			if (!MultiplayerSession.InActiveSession)
				return;
			if (_instance != null)
				return;
			var go = new GameObject("OniTogetherWorldTimelineUi");
			DontDestroyOnLoad(go);
			_instance = go.AddComponent<WorldTimelineUi>();
		}

		public static void DestroyUi()
		{
			if (_instance != null)
			{
				var go = _instance.gameObject;
				_instance = null;
				if (go != null)
					Destroy(go);
			}
		}

		public static void MarkDirty()
		{
			_dirty = true;
			_cacheVersion++;
			if (_instance == null && MultiplayerSession.InActiveSession && WorldTimelineService.IsPerWorldPauseActive)
				Ensure();
		}

		private void OnDestroy()
		{
			if (_shield != null)
			{
				Destroy(_shield.transform.parent.gameObject);
				_shield = null;
			}
			if (_bgTex != null)
			{
				Destroy(_bgTex);
				_bgTex = null;
			}
			if (_instance == this)
				_instance = null;
		}

		private void Update()
		{
			UncoverHiddenBar();
			if (!MultiplayerSession.InActiveSession || !Utils.IsInGame())
				return;

			// Allow BOTH Host and Clients to open the Checkpoint / Single-Planet Rollback dialog with Ctrl+F9!
			if (!MultiplayerSession.IsHost && !Utils.IsAnyTextInputFocused())
			{
				bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
				if (ctrl && Input.GetKeyDown(KeyCode.F9))
					QuickCheckpointScreen.Toggle();
			}

			if (_dirty)
			{
				_dirty = false;
				try { WorldSelector.Instance?.RefreshToggles(); }
				catch { }
			}
		}

		private void OnGUI()
		{
			if (!WorldTimelineService.IsPerWorldPauseActive || !Utils.IsInGame())
				return;
			if (ClusterManager.Instance == null || GameClock.Instance == null)
				return;
			if (QuickCheckpointScreen.IsOpen || ONI_Together.Menus.MultiplayerOverlay.IsOpen)
				return;
			if (PauseScreen.Instance != null && PauseScreen.Instance.gameObject.activeInHierarchy)
				return;
			if (ManagementMenu.Instance != null && ManagementMenu.Instance.IsFullscreenUIActive())
				return;
			if (ClusterMapScreen.Instance != null && ClusterMapScreen.Instance.IsActive())
				return;

			EnsureStyles();

			int activeWorld = PerPlayerOwnership.HomeWorldOf(ClusterManager.Instance.activeWorldId);
			if (activeWorld < 0)
				return;

			var state = WorldTimelineState.Instance;
			if (state == null)
				return;

			bool isPaused = WorldTimelineService.IsWorldPaused(activeWorld);
			int globalCycle = GameClock.Instance.GetCycle() + 1;
			int globalPct = Mathf.Clamp(Mathf.FloorToInt(GameClock.Instance.GetCurrentCycleAsPercentage() * 100f), 0, 99);

			int localCycle = globalCycle;
			int localPct = globalPct;
			WorldPauseReason reason = WorldPauseReason.None;
			if (state.Model.TryGetEntry(activeWorld, out var entry) && entry != null)
			{
				// A rocket in flight is only listed because it was frozen with its owner's planets; it runs on the global clock.
				if (WorldClockService.ResolveClockWorldId(activeWorld) >= 0)
				{
					localCycle = entry.ActiveCycle;
					localPct = entry.ActiveCyclePercent;
				}
				reason = entry.PauseReason;
			}

			string ownerKey = PerPlayerOwnership.OwnerOfWorld(activeWorld);
			string localKey = PerPlayerOwnership.LocalKey;
			bool canControl = WorldTimelineModel.CanControlWorldPause(localKey, ownerKey, MultiplayerSession.IsHost);
			var activeWc = ClusterManager.Instance.GetWorld(activeWorld);
			bool isAsteroid = activeWc != null && !activeWc.IsModuleInterior;
			bool isSecondaryClaimable = isAsteroid && string.IsNullOrEmpty(ownerKey) && !WorldTimelineService.IsClaimableHomeWorld(activeWorld);
			bool isMySecondary = isAsteroid && !string.IsNullOrEmpty(ownerKey)
				&& string.Equals(ownerKey, localKey, StringComparison.Ordinal)
				&& !WorldTimelineService.IsClaimableHomeWorld(activeWorld);

			if (_cachedVersion != _cacheVersion
				|| _cachedWorld != activeWorld
				|| _cachedPaused != isPaused
				|| _cachedReason != reason
				|| _cachedLocalCycle != localCycle
				|| _cachedLocalPct != localPct
				|| _cachedGlobalCycle != globalCycle
				|| _cachedGlobalPct != globalPct)
			{
				_cachedVersion = _cacheVersion;
				_cachedWorld = activeWorld;
				_cachedPaused = isPaused;
				_cachedReason = reason;
				_cachedLocalCycle = localCycle;
				_cachedLocalPct = localPct;
				_cachedGlobalCycle = globalCycle;
				_cachedGlobalPct = globalPct;

				string worldName = PodMailState.WorldName(activeWorld);
				string statusTag = isPaused
					? ((reason & WorldPauseReason.Offline) != 0 ? "离线冻结" : "已暂停")
					: "运行中";
				_cachedTitle = string.Format(
					CultureInfo.InvariantCulture,
					"「{0}」 本星 C{1} ({2:D2}%)  |  全局 C{3} ({4:D2}%)  [{5}]",
					worldName, localCycle, localPct, globalCycle, globalPct, statusTag);

				_cachedMyWorlds = WorldTimelineService.GetOwnedWorldIds(localKey);
				_cachedAnyMineRunning = false;
				for (int i = 0; i < _cachedMyWorlds.Count; i++)
				{
					if (!WorldTimelineService.IsWorldPaused(_cachedMyWorlds[i]))
					{
						_cachedAnyMineRunning = true;
						break;
					}
				}
			}

			int btnCount = 1; // "星球回档"
			if (canControl) btnCount++;
			if (_cachedMyWorlds.Count > 1) btnCount++;
			if (isSecondaryClaimable || isMySecondary) btnCount++;
			if (MultiplayerSession.IsHost) btnCount++;

			float titleW = (_labelStyle.CalcSize(new GUIContent(_cachedTitle)).x) + 32f;
			float btnsW = btnCount * 118f + 24f;
			float width = Mathf.Clamp(Mathf.Max(520f, Mathf.Max(titleW, btnsW)), 480f, Mathf.Max(480f, Screen.width - 24f));
			float height = 60f;
			float x = (Screen.width - width) * 0.5f;
			float y = 8f;

			var bar = new Rect(x, y, width, height);
			CoverBar(bar);
			GUILayout.BeginArea(bar, _boxStyle);
			GUILayout.BeginVertical();

			GUILayout.Label(_cachedTitle, isPaused ? _pausedLabelStyle : _labelStyle);

			GUILayout.BeginHorizontal();
			if (canControl)
			{
				if (GUILayout.Button(isPaused ? "恢复本星 (空格)" : "暂停本星 (空格)", _btnStyle, GUILayout.Height(22f)))
					WorldTimelineService.RequestWorldOp(WorldPauseOpKind.ToggleWorld, activeWorld);
			}

			if (_cachedMyWorlds.Count > 1)
			{
				if (GUILayout.Button(_cachedAnyMineRunning ? "暂停我全部星球" : "恢复我全部星球", _btnStyle, GUILayout.Height(22f)))
					WorldTimelineService.RequestWorldOp(_cachedAnyMineRunning ? WorldPauseOpKind.PauseAllMine : WorldPauseOpKind.ResumeAllMine, -1);
			}

			if (isSecondaryClaimable)
			{
				if (GUILayout.Button("认领此分星", _btnStyle, GUILayout.Height(22f)))
					WorldTimelineService.RequestWorldOp(WorldPauseOpKind.ClaimSecondary, activeWorld);
			}
			else if (isMySecondary)
			{
				if (GUILayout.Button("放弃此分星", _btnStyle, GUILayout.Height(22f)))
					WorldTimelineService.RequestWorldOp(WorldPauseOpKind.ReleaseSecondary, activeWorld);
			}

			if (GUILayout.Button("星球回档 (Ctrl+F9)", _btnStyle, GUILayout.Height(22f)))
				QuickCheckpointScreen.Toggle();

			if (MultiplayerSession.IsHost)
			{
				bool globalPaused = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused;
				string globalLabel = globalPaused
					? (WorldTimelineService.AutoGlobalPauseFromAllWorlds ? "全星已暂停" : "恢复全服")
					: "全服暂停";
				if (GUILayout.Button(globalLabel, _btnStyle, GUILayout.Height(22f)))
					WorldTimelineService.RequestWorldOp(WorldPauseOpKind.ToggleGlobalPause, -1);
			}

			GUILayout.EndHorizontal();
			GUILayout.EndVertical();
			GUILayout.EndArea();
		}

		private void EnsureStyles()
		{
			if (_boxStyle != null)
				return;

			_bgTex = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
			_bgTex.SetPixel(0, 0, new Color(0.10f, 0.12f, 0.17f, 0.86f));
			_bgTex.Apply();

			_boxStyle = new GUIStyle(GUI.skin.box)
			{
				padding = new RectOffset(8, 8, 4, 4),
			};
			_boxStyle.normal.background = _bgTex;

			_labelStyle = new GUIStyle(GUI.skin.label)
			{
				alignment = TextAnchor.MiddleCenter,
				fontSize = 13,
				fontStyle = FontStyle.Bold,
				wordWrap = false,
			};
			_labelStyle.normal.textColor = new Color(0.88f, 0.96f, 1.0f);

			_pausedLabelStyle = new GUIStyle(_labelStyle);
			_pausedLabelStyle.normal.textColor = new Color(1.0f, 0.80f, 0.35f);

			_btnStyle = new GUIStyle(GUI.skin.button)
			{
				fontSize = 12,
				padding = new RectOffset(6, 6, 2, 2),
			};
		}
	}

	/// <summary>Annotates WorldSelector sidebar rows with each planet's independent cycle &amp; pause tag.</summary>
	[HarmonyPatch(typeof(WorldSelector), nameof(WorldSelector.RefreshToggles))]
	internal static class WorldSelector_TimelineLabel_Patch
	{
		private static void Postfix(WorldSelector __instance)
		{
			try
			{
				if (!WorldTimelineService.IsPerWorldPauseActive || __instance?.worldRows == null)
					return;
				var state = WorldTimelineState.Instance;
				if (state == null)
					return;

				foreach (var kv in __instance.worldRows)
				{
					int wid = kv.Key;
					var toggle = kv.Value;
					if (toggle == null)
						continue;
					var hr = toggle.GetComponent<HierarchyReferences>();
					if (hr == null || !hr.HasReference("Label"))
						continue;
					var label = hr.GetReference<LocText>("Label");
					if (label == null)
						continue;

					var world = ClusterManager.Instance?.GetWorld(wid);
					if (world == null || world.IsModuleInterior)
						continue;

					string baseName = world.GetProperName();
					int cyc = state.Model.TryGetEntry(wid, out var e) && e != null
						? e.ActiveCycle
						: (GameClock.Instance != null ? GameClock.Instance.GetCycle() + 1 : 1);
					bool paused = WorldTimelineService.IsWorldPaused(wid);
					label.text = paused
						? $"[暂停 C{cyc}] {baseName}"
						: $"[C{cyc}] {baseName}";
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldTimelineUi] WorldSelector label update failed: {ex.Message}");
			}
		}
	}
}
